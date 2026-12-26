using System.Diagnostics;
using System.Security.Cryptography;
using System.Text;
using SealMark.Core;
using SealMark.Core.Crypto;
using SealMark.Core.Pdf;

string root = Path.GetFullPath(Path.Combine(AppContext.BaseDirectory, "../../../../.."));
string folder = Directory.CreateDirectory(Path.Combine(AppContext.BaseDirectory, Guid.NewGuid().ToString("N"))).FullName;
string FilePath(string name) {
	return Path.Combine(folder, name);
}

void Node(string file) {
	var start = new ProcessStartInfo("node") { WorkingDirectory = folder, UseShellExecute = false };
	start.ArgumentList.Add(Path.Combine(root, "tests/SealMark.Tests", file));
	start.ArgumentList.Add(root);
	using var process = Process.Start(start)!;
	process.WaitForExit();
	Check(process.ExitCode == 0, file);
}

void Check(bool success, string name) {
	if (!success) {
		throw new InvalidOperationException(name);
	}
	Console.WriteLine($"通过  {name}");
}

try {
	using var key = MlDsa65.GenerateKey();
	byte[] pk = key.PublicKey;
	byte[] message = RandomNumberGenerator.GetBytes(213);
	byte[] sig = MlDsa65.Sign(key, message);
	Check(MlDsa65.Verify(pk, message, sig), "ML-DSA-65");
	byte[] contextual = MlDsa65.Sign(key, message, "ctx"u8);
	Check(MlDsa65.Verify(pk, message, contextual, "ctx"u8) && !MlDsa65.Verify(pk, message, contextual), "上下文隔离");
	byte[] malformed = [.. sig];
	malformed[^1] = 56;
	Check(!MlDsa65.Verify(pk, message, malformed), "拒绝非法 hint");
	Check(!MlDsa65.Verify(pk, message, sig[..^1]) && !MlDsa65.Verify(pk, message, sig, new byte[256]), "拒绝错误签名长度和超长上下文");
	File.WriteAllBytes(FilePath("managed.ctx"), contextual);
	File.WriteAllBytes(FilePath("sha3.bin"), Keccak.Sha3_512(message));
	File.WriteAllBytes(FilePath("shake128.bin"), Keccak.Shake128(message, 201));
	File.WriteAllBytes(FilePath("shake256.bin"), Keccak.Shake256(message, 203));
	File.WriteAllBytes(FilePath("message.bin"), message);
	File.WriteAllBytes(FilePath("managed.sig"), sig);
	File.WriteAllText(FilePath("managed.pub"), MlDsa65.ExportPublicPem(pk));
	File.WriteAllText(FilePath("managed.key"), MlDsa65.ExportPrivatePem(key));
	Node("interop.mjs");
	Check(MlDsa65.Verify(pk, message, File.ReadAllBytes(FilePath("openssl.sig"))), "OpenSSL 使用托管私钥签名");
	byte[] native = MlDsa65.ImportPublicPem(File.ReadAllText(FilePath("openssl.pub")));
	Check(MlDsa65.Verify(native, message, File.ReadAllBytes(FilePath("native.sig"))), "OpenSSL 原生密钥与签名");
	foreach (string name in new[] { "openssl.key", "seed.key", "expanded.key" }) {
		if (!File.Exists(FilePath(name))) {
			continue;
		}
		using var imported = MlDsa65.ImportPrivatePem(File.ReadAllText(FilePath(name)));
		Check(native.SequenceEqual(imported.PublicKey) && MlDsa65.Verify(native, message, MlDsa65.Sign(imported, message)), name);
	}
	using (var expanded_managed = MlDsa65.ImportPrivatePem(File.ReadAllText(FilePath("managed-expanded.key")))) {
		Check(pk.SequenceEqual(expanded_managed.PublicKey) && MlDsa65.Verify(pk, message, MlDsa65.Sign(expanded_managed, message)), "managed-expanded.key");
	}

	var engine = new SealEngine();
	var trust = new TrustStore();
	trust.Add(pk);
	var meta = new SealMetadata("样本1", "report", "测试", "2026-12-26T00:00:00Z", new Dictionary<string, string> { ["机构"] = "A&B", ["2"] = "🔏", ["10"] = "a\n\"b\\" });
	Node("fixtures.mjs");
	byte[] Read(string name) {
		return File.ReadAllBytes(FilePath(name));
	}

	byte[] png = Read("seal.png");
	trust.Add(native);
	foreach (string name in new[] { "classic", "modern", "other" }) {
		var options = new StampOptions { Page = name == "modern" ? 1 : null, Xmm = 10, Ymm = 20, AngleDeg = 0 };
		byte[] stamped = engine.StampPdf(Read($"{name}.input"), png, key, meta, options);
		var result = engine.VerifyPdf(stamped, trust);
		Check(result.Valid && !result.Seal!.Payload.FullCanvas, $"盖章 {name} / {result.Reason}");
		File.WriteAllBytes(FilePath($"{name}.pdf"), stamped);
	}
	var classic = Read("classic.pdf");
	var wrong = new TrustStore();
	wrong.Add(native);
	Check(!engine.VerifyPdf(classic, wrong).Valid, "拒绝错误公钥");
	var resigned = engine.SignInPlace(classic, key, meta);
	Check(engine.VerifyPdf(resigned, trust).Valid, "原位重签");
	File.WriteAllBytes(FilePath("again.pdf"), resigned);
	var sparse = engine.StampPdf(Read("modern.input"), Read("sparse.png"), key, meta);
	Check(engine.VerifyPdf(sparse, trust).Valid && engine.InspectPdf(sparse).Payload.FullCanvas, "全画布回退");
	File.WriteAllBytes(FilePath("fallback.pdf"), sparse);
	var wm_options = new StampOptions {
		EnableWatermark = true,
		WatermarkOpacity = 0.06,
		WatermarkSizeMm = 85,
		WatermarkAngleDeg = -18
	};
	byte[] watermarked = engine.StampPdf(Read("modern.input"), png, key, meta, wm_options);
	string wm_latin1 = Encoding.Latin1.GetString(watermarked);
	var wm_result = engine.VerifyPdf(watermarked, trust);
	Check(wm_result.Valid && wm_latin1.Contains("/ExtGState", StringComparison.Ordinal) && wm_latin1.Contains("/BM /Multiply", StringComparison.Ordinal), "每页浅水印盖章与验真");
	byte[] wm_tampered = [.. watermarked];
	int op_idx = wm_latin1.IndexOf("/ca 0.06", StringComparison.Ordinal);
	Check(op_idx > 0, "定位水印透明度字段");
	wm_tampered[op_idx + 7] = (byte)'9';
	Check(!engine.VerifyPdf(wm_tampered, trust).Valid, "篡改水印透明度后验签失败");
	bool rejected = false;
	try {
		engine.StampPdf(Read("classic.input"), Read("tiny.png"), key, meta);
	}
	catch (InvalidDataException) {
		rejected = true;
	}
	Check(rejected, "拒绝容量不足的印章");
	var seal = engine.InspectPdf(classic);
	var channels = RandomNumberGenerator.GetBytes(256 * 256 * 3);
	byte[] before = [.. channels];
	var codec = new AlphaMaskedScatteredLsbCodec();
	var image = new SealImage(256, 256, channels, seal.Image.Alpha);
	codec.Embed(image, seal.Payload.Data);
	Check(codec.Extract(image).Data.SequenceEqual(seal.Payload.Data) &&
		Enumerable.Range(0, channels.Length).All(i => (Math.Abs(channels[i] - before[i]) <= 1) &&
			((image.Alpha![i / 3] >= 16) || (channels[i] == before[i]))), "通道偏差及透明区域保护");
	Node("tamper.mjs");
	foreach (string path in Directory.EnumerateFiles(folder, "bad-*.pdf")) {
		var result = engine.VerifyPdf(File.ReadAllBytes(path), trust);
		Check(!result.Valid, $"拒绝 {Path.GetFileName(path)} / {result.Reason}");
	}
	Node("cross.mjs");
}
finally {
	Directory.Delete(folder, true);
}
