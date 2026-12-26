import { readFileSync as read, readdirSync } from 'node:fs';
import { join } from 'node:path';
import { createHash, verify } from 'node:crypto';
import assert from 'node:assert/strict';

const html = read(join(process.argv[2], "SealMark.Verifier/SealVerifier.html"), "utf8");
const source = html.split('<script id="engine">')[1].split('</script>')[0];
const { verify_pdf, ml_verify, public_keys, shake128, shake256, sha3_512 } =
	new Function(source + '\nreturn { verify_pdf, ml_verify, public_keys, shake128, shake256, sha3_512 };')();
const keys = new Map();
for (const name of ["managed", "openssl"]) {
	const [key] = public_keys(read(name + ".pub", "utf8"));
	keys.set(key.kid, key);
	const sig = read(name === "managed" ? "managed.sig" : "native.sig");
	assert(ml_verify(key.pk, read("message.bin"), sig));
	if (name === "managed") {
		assert(ml_verify(key.pk, read("message.bin"), read("managed.ctx"), Buffer.from("ctx")));
	}
	sig[0] ^= 1;
	assert(!ml_verify(key.pk, read("message.bin"), sig));
}
const msg = read("message.bin");
for (const [name, digest, length] of [["shake128", shake128, 201], ["shake256", shake256, 203], ["sha3-512", sha3_512, 64]]) {
	const expected = createHash(name, { outputLength: length }).update(msg).digest();
	assert(expected.equals(digest(msg, length)));
	assert(expected.equals(read((name === "sha3-512" ? "sha3" : name) + ".bin")));
}
for (const name of readdirSync(".").filter(n => n.endsWith(".pdf"))) {
	const data = new Uint8Array(read(name));
	if (name.startsWith("bad-")) {
		let accepted = false;
		try {
			accepted = (await verify_pdf(data, keys)).valid;
		}
		catch (error) {
			assert(error instanceof Error);
		}
		assert(!accepted, name);
	}
	else {
		const info = await verify_pdf(data, keys);
		assert(info.valid, name);
		assert(verify(null, info.msg, read("managed.pub"), info.data.subarray(16, 3325)));
		assert(!(await verify_pdf(data, new Map())).valid);
		assert(info.meta.doc_id === "样本1");
		assert(info.meta.claims["2"] === "🔏");
		console.log("HTML + OpenSSL", name, info.width, info.height, info.sha3.slice(0, 16));
	}
}
