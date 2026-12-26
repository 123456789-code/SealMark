using System.Globalization;
using System.Text;

namespace SealMark.Core.Pdf;

public sealed record StampOptions {
	public int? Page { get; init; }
	public double? Xmm { get; init; }
	public double? Ymm { get; init; }
	public double SizeMm { get; init; } = 34;
	public double MarginRightMm { get; init; } = 15;
	public double MarginBottomMm { get; init; } = 18;
	public double AngleDeg { get; init; } = -6;
	public bool EnableWatermark { get; init; }
	public double WatermarkOpacity { get; init; } = 0.06;
	public double WatermarkSizeMm { get; init; } = 85;
	public double WatermarkAngleDeg { get; init; } = -18;
}

internal sealed partial class PdfDocument {
	private IEnumerable<PdfObject> Pages() {
		var stack = new Stack<PdfObject>();
		stack.Push(Get(Get(trailer["/Root"]).Dictionary["/Pages"]));
		var visited = new HashSet<int>();
		while (stack.TryPop(out var obj)) {
			if (!visited.Add(obj.Number)) {
				throw new InvalidDataException("页面树循环");
			}
			var dict = obj.Dictionary;
			if (dict["/Type"] == "/Page") {
				yield return obj;
			}
			else {
				var children = PdfSyntax.Items(Resolve(dict["/Kids"]));
				for (int i = children.Count - 1; i >= 0; i--) {
					stack.Push(Get(children[i]));
				}
			}
		}
	}

	private string? Inherit(Dictionary<string, string> page, string field) {
		var visited = new HashSet<int>();
		while (true) {
			if (page.TryGetValue(field, out var value)) {
				return Resolve(value);
			}
			if (!page.TryGetValue("/Parent", out var reference)) {
				return null;
			}
			var parent = Get(reference);
			if (!visited.Add(parent.Number)) {
				throw new InvalidDataException("页面父级循环");
			}
			page = parent.Dictionary;
		}
	}

	private double Numeric(string value) {
		double result = double.Parse(Resolve(value), CultureInfo.InvariantCulture);
		return double.IsFinite(result) ? result : throw new InvalidDataException("非法页面参数");
	}

	private string Transform(Dictionary<string, string> page, StampOptions options, SealImage image) {
		string bounds = Inherit(page, "/CropBox") ?? Inherit(page, "/MediaBox") ?? throw new InvalidDataException("没有页面边界");
		double[] box = PdfSyntax.Items(bounds).Select(Numeric).ToArray();
		int rotation = ((int)Numeric(Inherit(page, "/Rotate") ?? "0") % 360 + 360) % 360;
		double unit = Numeric(page.GetValueOrDefault("/UserUnit", "1"));
		double scale = 72 / (25.4 * unit);
		double width = box[2] - box[0], height = box[3] - box[1];
		double w = options.SizeMm * scale, h = w * image.Height / image.Width;
		double display_width = (rotation % 180 == 0) ? width : height;
		double x = (options.Xmm * scale ?? display_width - options.MarginRightMm * scale - w) + w / 2;
		double y = (options.Ymm ?? options.MarginBottomMm) * scale + h / 2;
		// 把显示坐标的中心和方向还原到未旋转的用户空间。
		(double cx, double cy) = rotation switch {
			0 => (x, y),
			90 => (width - y, x),
			180 => (width - x, height - y),
			270 => (y, height - x),
			_ => throw new InvalidDataException("页面旋转角度必须是 90 的倍数")
		};
		double radians = (options.AngleDeg + rotation) * Math.PI / 180;
		var (sin, cos) = Math.SinCos(radians);
		double a = w * cos, b = w * sin, c = -h * sin, d = h * cos;
		double e = box[0] + cx - (a + c) / 2, f = box[1] + cy - (b + d) / 2;
		double[] values = [a, b, c, d, e, f];
		if ((w <= 0) || (unit <= 0) || values.Any(v => !double.IsFinite(v))) {
			throw new ArgumentException("印章尺寸或位置错误");
		}
		return string.Join(' ', values.Select(v => v.ToString("0.######", CultureInfo.InvariantCulture)));
	}

	private PdfObject Content(string operators) {
		byte[] data = Encoding.ASCII.GetBytes(operators);
		return Add($"<< /Length {data.Length} >>", data);
	}

	private string CenteredTransform(Dictionary<string, string> page, double size_mm, double angle_deg, SealImage image) {
		string bounds = Inherit(page, "/CropBox") ?? Inherit(page, "/MediaBox") ?? throw new InvalidDataException("没有页面边界");
		double[] box = PdfSyntax.Items(bounds).Select(Numeric).ToArray();
		int rotation = ((int)Numeric(Inherit(page, "/Rotate") ?? "0") % 360 + 360) % 360;
		double unit = Numeric(page.GetValueOrDefault("/UserUnit", "1"));
		double scale = 72 / (25.4 * unit);
		double width = box[2] - box[0], height = box[3] - box[1];
		double w = size_mm * scale, h = w * image.Height / image.Width;
		double cx = width / 2, cy = height / 2;
		double radians = (angle_deg + rotation) * Math.PI / 180;
		var (sin, cos) = Math.SinCos(radians);
		double a = w * cos, b = w * sin, c = -h * sin, d = h * cos;
		double e = box[0] + cx - (a + c) / 2, f = box[1] + cy - (b + d) / 2;
		double[] values = [a, b, c, d, e, f];
		if ((w <= 0) || (unit <= 0) || values.Any(v => !double.IsFinite(v))) {
			throw new ArgumentException("水印尺寸或页面参数错误");
		}
		return string.Join(' ', values.Select(v => v.ToString("0.######", CultureInfo.InvariantCulture)));
	}

	private void DrawOnPage(PdfObject target, PdfObject seal, SealImage image, string matrix, PdfObject? gs_obj) {
		var page = target.Dictionary;
		var resources = PdfSyntax.Dict(Inherit(page, "/Resources") ?? "<< >>");
		var images = PdfSyntax.Dict(Resolve(resources.GetValueOrDefault("/XObject", "<< >>")));
		string img_name = $"/SealMark{seal.Number}";
		while (images.TryGetValue(img_name, out string? existing_ref) && (existing_ref != seal.Reference)) {
			img_name += "_";
		}
		images[img_name] = seal.Reference;
		resources["/XObject"] = PdfSyntax.Format(images);

		string gs_op = "";
		if (gs_obj != null) {
			var gstates = PdfSyntax.Dict(Resolve(resources.GetValueOrDefault("/ExtGState", "<< >>")));
			string gs_name = $"/SealMarkGS{gs_obj.Number}";
			while (gstates.TryGetValue(gs_name, out string? existing_gs) && (existing_gs != gs_obj.Reference)) {
				gs_name += "_";
			}
			gstates[gs_name] = gs_obj.Reference;
			resources["/ExtGState"] = PdfSyntax.Format(gstates);
			gs_op = $"{gs_name} gs\n";
		}

		page["/Resources"] = PdfSyntax.Format(resources);
		var contents = new List<string>();
		if (page.TryGetValue("/Contents", out string? old) && (old != "null")) {
			string value = Resolve(old);
			if (value.StartsWith('[')) {
				contents.AddRange(PdfSyntax.Items(value));
			}
			else {
				contents.Add(old);
			}
		}
		contents.Insert(0, Content("q\n").Reference);
		contents.Add(Content($"\nQ\nq\n{gs_op}{matrix} cm\n{img_name} Do\nQ\n").Reference);
		page["/Contents"] = $"[{string.Join(' ', contents)}]";
		target.Body = PdfSyntax.Format(page);
	}

	public (PdfObject, SealImage) Stamp(byte[] png, StampOptions options) {
		var image = Flate.ReadPng(png);
		var pages = Pages().ToList();
		int index = (options.Page ?? pages.Count) - 1;
		if ((uint)index >= pages.Count) {
			throw new ArgumentOutOfRangeException(nameof(options), "页码超出范围");
		}
		var seal = NewImage(image);

		if (options.EnableWatermark) {
			double opacity = Math.Clamp(options.WatermarkOpacity, 0.01, 0.50);
			string op_str = opacity.ToString("0.####", CultureInfo.InvariantCulture);
			var gs_obj = Add($"<< /Type /ExtGState /BM /Multiply /ca {op_str} /CA {op_str} >>");
			foreach (PdfObject page_obj in pages) {
				string wm_matrix = CenteredTransform(page_obj.Dictionary, options.WatermarkSizeMm, options.WatermarkAngleDeg, image);
				DrawOnPage(page_obj, seal, image, wm_matrix, gs_obj);
			}
		}

		var target = pages[index];
		string stamp_matrix = Transform(target.Dictionary, options, image);
		DrawOnPage(target, seal, image, stamp_matrix, null);
		return (seal, image);
	}
}
