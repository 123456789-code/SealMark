using System.Formats.Asn1;
using System.Security.Cryptography;

namespace SealMark.Core.Crypto;

public static partial class MlDsa65 {
	private const string OID = "2.16.840.1.101.3.4.3.18";

	private static AsnWriter BeginKey(bool is_private) {
		var writer = new AsnWriter(AsnEncodingRules.DER);
		writer.PushSequence();
		if (is_private) {
			writer.WriteInteger(0);
		}
		using (writer.PushSequence()) {
			writer.WriteObjectIdentifier(OID);
		}
		return writer;
	}

	private static AsnReader ReadKey(string pem, bool is_private) {
		string label = is_private ? "PRIVATE KEY" : "PUBLIC KEY";
		pem = pem.Trim().TrimStart('\uFEFF');
		PemFields fields = PemEncoding.Find(pem);
		if ((pem[fields.Label] != label) || (fields.Location.GetOffsetAndLength(pem.Length).Length != pem.Length)) {
			throw new CryptographicException($"需要单个 {label} PEM 块");
		}
		var reader = new AsnReader(Convert.FromBase64String(pem[fields.Base64Data]), AsnEncodingRules.DER);
		var key = reader.ReadSequence();
		reader.ThrowIfNotEmpty();
		if (is_private && (key.ReadInteger() != 0)) {
			throw new CryptographicException("PKCS#8 版本错误");
		}
		var algorithm = key.ReadSequence();
		if (algorithm.ReadObjectIdentifier() != OID) {
			throw new CryptographicException("需要 ML-DSA-65 密钥");
		}
		algorithm.ThrowIfNotEmpty();
		return key;
	}

	public static string ExportPublicPem(ReadOnlySpan<byte> public_key) {
		if (public_key.Length != PUBLIC_BYTES) {
			throw new CryptographicException("公钥长度错误");
		}
		var writer = BeginKey(false);
		writer.WriteBitString(public_key);
		writer.PopSequence();
		return PemEncoding.WriteString("PUBLIC KEY", writer.Encode());
	}

	public static byte[] ImportPublicPem(string pem) {
		var reader = ReadKey(pem, false);
		byte[] pk = reader.ReadBitString(out int unused);
		reader.ThrowIfNotEmpty();
		if ((unused != 0) || (pk.Length != PUBLIC_BYTES)) {
			throw new CryptographicException("公钥格式错误");
		}
		return pk;
	}

	public static string ExportPrivatePem(SigningKey key) {
		ObjectDisposedException.ThrowIf(key.Disposed, key);
		var writer = BeginKey(true);
		using (writer.PushOctetString()) {
			if (key.Seed is null) {
				writer.WriteOctetString(key.Expanded);
			}
			else {
				using (writer.PushSequence()) {
					writer.WriteOctetString(key.Seed);
					writer.WriteOctetString(key.Expanded);
				}
			}
		}
		writer.PopSequence();
		byte[] der = writer.Encode();
		try {
			return PemEncoding.WriteString("PRIVATE KEY", der);
		}
		finally {
			CryptographicOperations.ZeroMemory(der);
			writer.Reset();
		}
	}

	public static SigningKey ImportPrivatePem(string pem) {
		var reader = ReadKey(pem, true);
		byte[] bytes = reader.ReadOctetString();
		reader.ThrowIfNotEmpty();
		try {
			var choice = new AsnReader(bytes, AsnEncodingRules.DER);
			if (choice.PeekTag() == Asn1Tag.PrimitiveOctetString) {
				byte[] expanded = choice.ReadOctetString();
				choice.ThrowIfNotEmpty();
				return FromExpanded(expanded);
			}
			if (choice.PeekTag() == Asn1Tag.Sequence) {
				var both = choice.ReadSequence();
				choice.ThrowIfNotEmpty();
				byte[] seed = both.ReadOctetString();
				byte[] sk = both.ReadOctetString();
				both.ThrowIfNotEmpty();
				using var cleanup = new SecretBuffers(seed, sk);
				var key = FromSeed(seed);
				if (!CryptographicOperations.FixedTimeEquals(key.Expanded, sk)) {
					key.Dispose();
					throw new CryptographicException("种子与展开私钥不一致");
				}
				return key;
			}
			byte[] raw = choice.ReadOctetString(new Asn1Tag(TagClass.ContextSpecific, 0));
			using var clear = new SecretBuffers(raw);
			choice.ThrowIfNotEmpty();
			return FromSeed(raw);
		}
		finally {
			CryptographicOperations.ZeroMemory(bytes);
		}
	}

	private sealed class SecretBuffers(params byte[][] buffers) : IDisposable {
		public void Dispose() {
			foreach (byte[] buffer in buffers) {
				CryptographicOperations.ZeroMemory(buffer);
			}
		}
	}
}
