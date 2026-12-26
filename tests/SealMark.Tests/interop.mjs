import { generateKeyPairSync, sign, verify, createPrivateKey, createPublicKey } from 'node:crypto';
import { readFileSync as read, writeFileSync as write } from 'node:fs';
import assert from 'node:assert/strict';

console.log('Node', process.version, 'OpenSSL', process.versions.openssl);
const msg = read('message.bin');
const pk = createPublicKey(read('managed.pub'));
const sk = createPrivateKey(read('managed.key'));
assert.equal(sk.asymmetricKeyType, 'ml-dsa-65');
assert(verify(null, msg, pk, read('managed.sig')));
assert(verify(null, msg, createPublicKey(sk), read('managed.sig')));
write('openssl.sig', sign(null, msg, sk));
const pair = generateKeyPairSync('ml-dsa-65');
const der = pair.privateKey.export({ type: 'pkcs8', format: 'der' });
assert((der.length === 4098) || (der.length === 54), `未预期的 PKCS#8 长度 ${der.length}`);
write('openssl.key', pair.privateKey.export({ type: 'pkcs8', format: 'pem' }));
write('openssl.pub', pair.publicKey.export({ type: 'spki', format: 'pem' }));
write('native.sig', sign(null, msg, pair.privateKey));
function save_key(name, algorithm, prefix, value) {
	const [outer, inner] = prefix.split('/');
	const encoded = Buffer.concat([Buffer.from(outer, 'hex'), algorithm, Buffer.from(inner, 'hex'), value]);
	write(name, '-----BEGIN PRIVATE KEY-----\n' + encoded.toString('base64').match(/.{1,64}/g).join('\n') + '\n-----END PRIVATE KEY-----\n');
}
if (der.length === 4098) {
	const algorithm = der.subarray(4, 20);
	save_key('seed.key', algorithm, '3034/04228020', der.subarray(30, 62));
	save_key('expanded.key', algorithm, '30820fd8/04820fc404820fc0', der.subarray(66));
}
else {
	write('seed.key', pair.privateKey.export({ type: 'pkcs8', format: 'pem' }));
}
const managed_der = Buffer.from(read('managed.key', 'utf8').replace(/-----[^-]+-----|\s+/g, ''), 'base64');
save_key('managed-expanded.key', managed_der.subarray(4, 20), '30820fd8/04820fc404820fc0', managed_der.subarray(66));
