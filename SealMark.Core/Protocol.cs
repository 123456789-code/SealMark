using System.Buffers.Binary;
using System.Security.Cryptography;
using System.Text;
using System.Text.Json;
using SealMark.Core.Crypto;

namespace SealMark.Core;

public sealed record SealMetadata(string DocId, string DocType, string Issuer, string IssuedAt, IReadOnlyDictionary<string, string> Claims) {
	private static readonly UTF8Encoding UTF8 = new(false, true);

	// 与浏览器共用唯一的字符串编码，避免运行时默认转义策略的差异。
	private static string Quote(string value) {
		ArgumentNullException.ThrowIfNull(value);
		var result = new StringBuilder("\"");
		foreach (char c in value) {
			if (c is '"' or '\\') {
				result.Append('\\').Append(c);
			}
			else if (c < 32) {
				result.Append($"\\u{(int)c:x4}");
			}
			else {
				result.Append(c);
			}
		}
		return result.Append('"').ToString();
	}

	public byte[] CanonicalJson() {
		string claims = string.Join(',', Claims.OrderBy(p => p.Key, StringComparer.Ordinal).Select(p => $"{Quote(p.Key)}:{Quote(p.Value)}"));
		return UTF8.GetBytes($"{{\"doc_id\":{Quote(DocId)},\"doc_type\":{Quote(DocType)},\"issuer\":{Quote(Issuer)},\"issued_at\":{Quote(IssuedAt)},\"claims\":{{{claims}}}}}");
	}

	internal static SealMetadata Parse(byte[] raw) {
		using var json = JsonDocument.Parse(raw);
		var root = json.RootElement;
		var claims = root.GetProperty("claims").EnumerateObject().ToDictionary(p => p.Name, p => p.Value.GetString()!, StringComparer.Ordinal);
		var meta = new SealMetadata(root.GetProperty("doc_id").GetString()!, root.GetProperty("doc_type").GetString()!,
			root.GetProperty("issuer").GetString()!, root.GetProperty("issued_at").GetString()!, claims);
		if (!raw.AsSpan().SequenceEqual(meta.CanonicalJson())) {
			throw new InvalidDataException("非规范 IMSL 元数据");
		}
		return meta;
	}
}

public sealed class TrustStore {
	private readonly Dictionary<string, byte[]> Keys = [];

	public string Add(ReadOnlySpan<byte> public_key) {
		if (public_key.Length != MlDsa65.PUBLIC_BYTES) {
			throw new CryptographicException("公钥长度错误");
		}
		string kid = Convert.ToHexStringLower(Keccak.Shake256(public_key, 8));
		if (Keys.TryGetValue(kid, out var existing) && !public_key.SequenceEqual(existing)) {
			throw new CryptographicException("kid 冲突");
		}
		Keys[kid] = public_key.ToArray();
		return kid;
	}

	public string AddPem(string pem) {
		return Add(MlDsa65.ImportPublicPem(pem));
	}

	internal byte[]? Find(string kid) {
		return Keys.GetValueOrDefault(kid);
	}
}

internal static class Crc32 {
	public static uint Compute(ReadOnlySpan<byte> bytes) {
		uint crc = uint.MaxValue;
		foreach (byte value in bytes) {
			crc ^= value;
			for (int i = 0; i < 8; i++) {
				crc = ((crc & 1) != 0) ? (crc >> 1) ^ 0xedb88320 : crc >> 1;
			}
		}
		return ~crc;
	}
}

internal static class Protocol {
	public const int HEADER = 16;
	public const int FIXED_SIZE = HEADER + MlDsa65.SIGNATURE_BYTES + 4;
	private static ReadOnlySpan<byte> Magic => "IMSL\x01\x01"u8;

	public static int Length(ReadOnlySpan<byte> header) {
		return ((header.Length >= HEADER) && header.StartsWith(Magic)) ? FIXED_SIZE + BinaryPrimitives.ReadUInt16BigEndian(header[14..]) : 0;
	}

	public static bool Check(ReadOnlySpan<byte> data) {
		return ((data.Length >= FIXED_SIZE) && (data.Length == Length(data)) && (Crc32.Compute(data[..^4]) == BinaryPrimitives.ReadUInt32BigEndian(data[^4..])));
	}

	public static byte[] Message(ReadOnlySpan<byte> header, ReadOnlySpan<byte> hash, ReadOnlySpan<byte> metadata) {
		return [.. "IMSL-V1\n"u8, .. header, .. hash, .. metadata];
	}

	public static byte[] Create(SealMetadata meta, SigningKey key, byte[] hash) {
		byte[] json = meta.CanonicalJson();
		byte[] header = [.. Magic, .. Keccak.Shake256(key.PublicKey, 8), 0, 0];
		BinaryPrimitives.WriteUInt16BigEndian(header.AsSpan(14), checked((ushort)json.Length));
		byte[] signature = MlDsa65.Sign(key, Message(header, hash, json));
		byte[] data = [.. header, .. signature, .. json, 0, 0, 0, 0];
		BinaryPrimitives.WriteUInt32BigEndian(data.AsSpan(data.Length - 4), Crc32.Compute(data.AsSpan(..^4)));
		return data;
	}
}
