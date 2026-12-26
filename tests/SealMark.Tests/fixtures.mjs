import { crc32, deflateSync } from "node:zlib";
import { writeFileSync as write } from "node:fs";

function u32(n) {
	const b = Buffer.alloc(4);
	b.writeUInt32BE(n);
	return b;
}

function chunk(type, bytes) {
	const body = Buffer.concat([Buffer.from(type), bytes]);
	return Buffer.concat([u32(bytes.length), body, u32(crc32(body))]);
}

function make_png(size, radius) {
	const pixels = Buffer.alloc(size * (size * 4 + 1));
	for (let y = 0; y < size; y++) {
		for (let x = 0; x < size; x++) {
			const d = Math.hypot(x - size / 2, y - size / 2);
			const ink = (d < radius) && ((d > radius - 8) || (Math.abs(x - y) < 9) || (Math.abs(size - x - y) < 9));
			const pos = y * (size * 4 + 1) + 1 + x * 4;
			pixels.set([189, 28, 39, ink ? 255 : 0], pos);
		}
	}
	return Buffer.concat([
		Buffer.from("89504e470d0a1a0a", "hex"),
		chunk("IHDR", Buffer.concat([u32(size), u32(size), Buffer.from([8, 6, 0, 0, 0])])),
		chunk("IDAT", deflateSync(pixels)), chunk("IEND", Buffer.alloc(0))
	]);
}

function make_pdf(modern, label) {
	let text = modern ? "%PDF-1.7\n" : "%PDF-1.4\n";
	const offsets = [];
	function add(id, value) {
		offsets[id] = text.length;
		text += id + " 0 obj\n" + value + "\nendobj\n";
	}
	function stream(dict, bytes) {
		const data = deflateSync(bytes);
		return "<< " + dict + " /Filter /FlateDecode /Length " + data.length + " >>\nstream\n" + data.toString("latin1") + "\nendstream";
	}
	add(1, "<< /Type /Catalog /Pages 2 0 R >>");
	add(2, "<< /Type /Pages /Count 2 /Kids [3 0 R 4 0 R] /Resources 7 0 R /MediaBox [0 0 595 842] >>");
	const page = "<< /Type /Page /Parent 2 0 R /Contents 5 0 R >>";
	if (!modern) {
		add(3, page);
		add(4, page);
	}
	const ops = "0.5 g 40 30 80 90 re f\n";
	add(5, "<< /Length 8 0 R >>\nstream\n" + ops + "endstream");
	add(6, "<< /Title (" + label + " \\(nested\\) endobj) >>");
	add(7, "<< /XObject << >> >>");
	add(8, String(ops.length));
	let start = text.length;
	if (modern) {
		const header = "3 0 4 " + (page.length + 1) + " ";
		add(9, stream("/Type /ObjStm /N 2 /First " + header.length, header + page + " " + page));
		offsets[10] = start = text.length;
		const entries = Buffer.alloc(11 * 8);
		for (let i = 0; i < 11; i++) {
			const packed = (i === 3) || (i === 4);
			const p = 8 * i;
			entries[p + 1] = packed ? 2 : (i ? 1 : 0);
			entries.writeUInt32BE(packed ? 9 : (offsets[i] || 0), p + 2);
			entries.writeUInt16BE(packed ? i - 3 : (i ? 0 : 65535), p + 6);
		}
		add(10, stream("/Type /XRef /Root 1 0 R /Info 6 0 R /Size 11 /W [1 4 2] /Index [0 11] /DecodeParms << /Predictor 15 /Columns 7 >>", entries));
	}
	else {
		text += "xref\n0 9\n0000000000 65535 f \n";
		for (let i = 1; i < 9; i++) {
			text += String(offsets[i]).padStart(10, "0") + " 00000 n \n";
		}
		text += "trailer\n<< /Size 9 /Root 1 0 R /Info 6 0 R >>\n";
	}
	return Buffer.from(text + "startxref\n" + start + "\n%%EOF\n", "latin1");
}
write("classic.input", make_pdf(false, "Alpha"));
write("other.input", make_pdf(false, "Bravo"));
write("modern.input", make_pdf(true, "Gamma"));
write("seal.png", make_png(256, 116));
write("sparse.png", make_png(128, 20));
write("tiny.png", make_png(64, 30));
