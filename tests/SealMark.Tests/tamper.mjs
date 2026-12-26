import { readFileSync as read, writeFileSync as write } from "node:fs";
import { deflateSync, inflateSync } from "node:zlib";
import assert from "node:assert/strict";

const original = read("classic.pdf");
const text = original.toString("latin1");
const start = Number(/startxref\n(\d+)/.exec(text)[1]);
const altered = Buffer.from(original);
const bit = altered.indexOf("0.5 g");
assert(bit > 0);
altered[bit + 2] ^= 1;
write("bad-body.pdf", altered);
write("bad-info.pdf", Buffer.from(text.replace("Alpha", "Blpha"), "latin1"));
write("bad-tail.pdf", Buffer.concat([original, Buffer.from("\n")]));
const extra = "6 0 obj\n<< /Title (new) >>\nendobj\n";
const update = extra + "xref\n6 1\n" + String(text.length).padStart(10, "0") +
	" 00000 n \ntrailer\n<< /Size 13 /Prev " + start + " /Root 1 0 R /Info 6 0 R >>\nstartxref\n" +
	(text.length + extra.length) + "\n%%EOF\n";
write("bad-update.pdf", Buffer.from(text + update, "latin1"));

// 重新计算流长度和 xref 偏移，确保图像篡改后仍是有效的 PDF。
function replace_image(data, name, transform) {
	const pdf = data.toString("latin1");
	const xref = Number(/startxref\n(\d+)/.exec(pdf)[1]);
	const id = Number(/%IMSL-v1 (\d+)/.exec(pdf)[1]);
	const offset = Number(pdf.slice(xref).split("\n")[2 + id].slice(0, 10));
	const begin = pdf.indexOf("\nstream\n", offset) + 8;
	const end = xref - "\nendstream\nendobj\n".length;
	const compressed = transform(data.subarray(begin, end)).toString("latin1");
	const header = pdf.slice(offset, begin).replace(/\/Length \d+/, "/Length " + compressed.length);
	const body = pdf.slice(0, offset) + header + compressed + pdf.slice(end, xref);
	write(name, Buffer.from(body + pdf.slice(xref).replace(/startxref\n\d+/, "startxref\n" + body.length), "latin1"));
}
let logo;
replace_image(original, "bad-pixel.pdf", compressed => {
	logo = compressed;
	const rgb = inflateSync(compressed);
	rgb[12345] ^= 2;
	return deflateSync(rgb);
});
replace_image(read("other.pdf"), "bad-transplant.pdf", () => logo);
