using SealMark.Core.Crypto;

namespace SealMark.Core.Pdf;

public sealed record SealCandidate(int ObjectNumber, SealImage Image, bool HasMask);

public sealed record SealInspection(SealMetadata Metadata, string Kid, string Sha3, SealImage Image, StegoPayload Payload) {
	public string Algorithm => "ML-DSA-65";
}

public sealed record Verification(bool Valid, string Reason, SealInspection? Seal);

public sealed class SealEngine(IStegoCodec? codec = null) {
	private readonly IStegoCodec Codec = codec ?? new AlphaMaskedScatteredLsbCodec();

	public static SealImage ReadSealPng(byte[] png) {
		return Flate.ReadPng(png);
	}

	public IReadOnlyList<SealCandidate> ListCandidates(byte[] pdf) {
		var doc = new PdfReader(pdf).Read();
		return doc.Candidates().Select(c => new SealCandidate(c.ObjectNumber, c.Image, c.HasMask)).ToArray();
	}

	public byte[] SignInPlace(byte[] pdf, SigningKey key, SealMetadata metadata, int? image_number = null) {
		var doc = new PdfReader(pdf).Read();
		return Sign(doc, doc.Existing(image_number), key, metadata);
	}

	public byte[] StampPdf(byte[] pdf, byte[] png, SigningKey key, SealMetadata metadata, StampOptions? options = null) {
		var doc = new PdfReader(pdf).Read();
		return Sign(doc, doc.Stamp(png, options ?? new StampOptions()), key, metadata);
	}

	private byte[] Sign(PdfDocument document, (PdfObject Obj, SealImage Image) target, SigningKey key, SealMetadata metadata) {
		var (obj, image) = target;
		byte[] hash = Keccak.Sha3_512(document.Write(obj, image.Masked()));
		Codec.Embed(image, Protocol.Create(metadata, key, hash));
		return document.Write(obj, Flate.Encode(image.Rgb));
	}

	public SealInspection InspectPdf(byte[] pdf) {
		var document = new PdfReader(pdf).Read();
		var (obj, image) = document.Signed(pdf);
		var payload = Codec.Extract(image);
		byte[] bytes = payload.Data;
		if (!Protocol.Check(bytes)) {
			throw new InvalidDataException("IMSL 校验错误");
		}
		string kid = Convert.ToHexStringLower(bytes.AsSpan(6, 8));
		string hash = Convert.ToHexStringLower(Keccak.Sha3_512(document.Write(obj, image.Masked())));
		var meta = SealMetadata.Parse(bytes[(Protocol.FIXED_SIZE - 4)..^4]);
		return new SealInspection(meta, kid, hash, image, payload);
	}

	public Verification VerifyPdf(byte[] pdf, TrustStore trust) {
		SealInspection seal;
		try {
			seal = InspectPdf(pdf);
		}
		catch (Exception error) when (error is not OutOfMemoryException) {
			return new Verification(false, error.Message, null);
		}
		byte[]? key = trust.Find(seal.Kid);
		if (key == null) {
			return new Verification(false, "没有匹配的可信公钥", seal);
		}
		ReadOnlySpan<byte> data = seal.Payload.Data;
		byte[] message = Protocol.Message(data[..Protocol.HEADER], Convert.FromHexString(seal.Sha3), data[(Protocol.FIXED_SIZE - 4)..^4]);
		bool valid = MlDsa65.Verify(key, message, data.Slice(Protocol.HEADER, MlDsa65.SIGNATURE_BYTES));
		return new Verification(valid, valid ? "签名有效" : "签名无效", seal);
	}
}
