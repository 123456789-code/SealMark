import assert from "node:assert/strict";
import { spawnSync as spawn_sync } from "node:child_process";
import { openSync as open, closeSync as close, readFileSync as read, copyFileSync as copy, mkdtempSync as temp, readdirSync as files, rmSync as remove } from "node:fs";
import { dirname, join, resolve } from "node:path";

const root = resolve(import.meta.dirname, "../..");
const cli = join(root, "SealMark.Cli/bin/Release/net10.0/SealMark.Cli.dll");
const base = join(root, "tests/SealMark.Tests/bin/Release/net10.0");
const folder = temp(join(base, "cli-"));

function run(expected, ...args) {
	const log = open("stdout.txt", "w");
	try {
		const result = spawn_sync("dotnet", [cli, ...args], { stdio: ["inherit", log, "inherit"] });
		assert.ifError(result.error);
		assert.equal(result.status, expected, args.join(" "));
	}
	finally {
		close(log);
	}
	const output = read("stdout.txt", "utf8");
	console.log(args[0], output.split(/\r?\n/)[0]);
	return output;
}

try {
	process.chdir(folder);
	await import("./fixtures.mjs");
	run(0, "keygen", "--out", "keys", "--alg", "ml-dsa-65");
	run(0, "keygen", "--out", "other");
	copy("other/public_key.pem", "keys/second.pem");
	const key = ["--key", "keys/private_key.pem"];
	for (const name of ["modern", "classic", "other"]) {
		run(0, "stamp", "--pdf", name + ".input", "--seal", "seal.png", ...key, "--out", name + ".pdf",
			"--page", name === "modern" ? "1" : "last", "--size-mm", "34", "--angle-deg", "-6");
		run(0, "verify", "--pdf", name + ".pdf", "--trust-dir", "keys");
	}
	run(0, "stamp", "--pdf", "modern.input", "--seal", "seal.png", ...key, "--out", "watermarked.pdf",
		"--watermark", "true", "--watermark-opacity", "0.06", "--watermark-size-mm", "85", "--watermark-angle-deg", "-18");
	run(0, "verify", "--pdf", "watermarked.pdf", "--trust-dir", "keys");
	run(0, "sign", "--pdf", "classic.pdf", ...key, "--doc-id", "cli-001", "--claim", "test=a=b");
	const signed = ["--pdf", "classic.signed.pdf"];
	const pub = ["--pub", "keys/public_key.pem"];
	assert.match(run(0, "inspect", ...signed), /"test":"a=b"/);
	assert.match(run(0, "verify", ...signed, ...pub), /"doc_id":"cli-001"/);
	run(1, "verify", ...signed, "--pub", "other/public_key.pem");
	await import("./tamper.mjs");
	for (const name of files(".").filter(n => n.startsWith("bad-"))) {
		run(1, "verify", "--pdf", name, ...pub);
	}
	console.log("CLI 端到端测试通过");
}
finally {
	process.chdir(root);
	if (dirname(folder) === base) {
		remove(folder, { recursive: true });
	}
}
