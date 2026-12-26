using System.Diagnostics;
using System.IO;
using System.Security.Cryptography;
using System.Text;
using System.Windows.Media.Imaging;
using SealMark.Core;
using SealMark.Core.Pdf;

namespace SealMark.Studio.Services;

public sealed record LoadedSealAsset(
	string SourcePath,
	byte[] PngBytes,
	SealImage Image,
	BitmapSource PreviewBitmap);

public static class SealAssetLoader {
	private const int SVG_RASTER_SIZE = 640;

	public static (string SourcePath, byte[] PngBytes, SealImage Image) LoadRaw(string file_path) {
		string full_path = Path.GetFullPath(file_path);
		if (!File.Exists(full_path)) {
			throw new FileNotFoundException("找不到印章文件", full_path);
		}

		string ext = Path.GetExtension(full_path).ToLowerInvariant();
		byte[] png_bytes;
		if (ext == ".png") {
			png_bytes = File.ReadAllBytes(full_path);
		}
		else if (ext == ".svg") {
			png_bytes = RasterizeSvgWithCache(full_path);
		}
		else {
			throw new NotSupportedException($"暂不支持的印章格式 {ext}，请使用透明底 .png 或矢量 .svg。");
		}

		SealImage seal_image = SealEngine.ReadSealPng(png_bytes);
		return (full_path, png_bytes, seal_image);
	}

	public static LoadedSealAsset Load(string file_path) {
		(string full_path, byte[] png_bytes, SealImage seal_image) = LoadRaw(file_path);
		BitmapSource preview = PdfPreviewService.SealImageToBitmap(seal_image);
		return new LoadedSealAsset(full_path, png_bytes, seal_image, preview);
	}

	private static byte[] RasterizeSvgWithCache(string svg_path) {
		byte[] svg_bytes = File.ReadAllBytes(svg_path);
		string hash = Convert.ToHexStringLower(SHA256.HashData(svg_bytes))[..16];
		string cache_dir = Path.Combine(StudioSettings.SettingsDir(), "seal_cache");
		Directory.CreateDirectory(cache_dir);
		string cached_png = Path.Combine(cache_dir, $"svg_{SVG_RASTER_SIZE}_{hash}.png");
		if (File.Exists(cached_png)) {
			return File.ReadAllBytes(cached_png);
		}

		string browser = FindBrowserExe();
		string temp_dir = Path.Combine(Path.GetTempPath(), $"sealmark_svg_{Guid.NewGuid():N}");
		Directory.CreateDirectory(temp_dir);
		try {
			string svg_text = Encoding.UTF8.GetString(svg_bytes).TrimStart('\uFEFF');
			string html_file = Path.Combine(temp_dir, "seal.html");
			string out_png = Path.Combine(temp_dir, "seal.png");
			string prof_dir = Path.Combine(temp_dir, "prof");
			string html = $"<!doctype html><html><head><meta charset=\"utf-8\"><style>html,body{{margin:0;padding:0;width:{SVG_RASTER_SIZE}px;height:{SVG_RASTER_SIZE}px;background:transparent;overflow:hidden;display:flex;align-items:center;justify-content:center}}svg{{width:{SVG_RASTER_SIZE}px;height:{SVG_RASTER_SIZE}px;display:block}}</style></head><body>{svg_text}</body></html>";
			File.WriteAllText(html_file, html, new UTF8Encoding(false));

			var psi = new ProcessStartInfo {
				FileName = browser,
				UseShellExecute = false,
				CreateNoWindow = true,
				RedirectStandardOutput = false,
				RedirectStandardError = false
			};
			psi.ArgumentList.Add("--headless=new");
			psi.ArgumentList.Add("--disable-gpu");
			psi.ArgumentList.Add("--no-sandbox");
			psi.ArgumentList.Add("--no-first-run");
			psi.ArgumentList.Add("--no-default-browser-check");
			psi.ArgumentList.Add("--default-background-color=00000000");
			psi.ArgumentList.Add("--force-device-scale-factor=1");
			psi.ArgumentList.Add($"--window-size={SVG_RASTER_SIZE},{SVG_RASTER_SIZE}");
			psi.ArgumentList.Add($"--user-data-dir={prof_dir}");
			psi.ArgumentList.Add($"--screenshot={out_png}");
			psi.ArgumentList.Add(new Uri(html_file).AbsoluteUri);

			using Process proc = Process.Start(psi) ?? throw new InvalidOperationException("无法启动本机浏览器渲染 SVG 印章。");
			proc.WaitForExit(15000);
			if (!File.Exists(out_png)) {
				throw new InvalidOperationException("SVG 无损栅格化失败，请确认本机已安装 Microsoft Edge 或直接选择 8 位透明 PNG 印章。");
			}
			byte[] png = File.ReadAllBytes(out_png);
			File.WriteAllBytes(cached_png, png);
			return png;
		}
		finally {
			try {
				Directory.Delete(temp_dir, true);
			}
			catch {
				// 忽略临时目录占用
			}
		}
	}

	private static string FindBrowserExe() {
		string[] candidates = [
			@"C:\Program Files (x86)\Microsoft\Edge\Application\msedge.exe",
			@"C:\Program Files\Microsoft\Edge\Application\msedge.exe",
			@"C:\Program Files\Google\Chrome\Application\chrome.exe",
			@"C:\Program Files (x86)\Google\Chrome\Application\chrome.exe"
		];
		foreach (string p in candidates) {
			if (File.Exists(p)) {
				return p;
			}
		}
		throw new FileNotFoundException("未找到 Microsoft Edge 或 Chrome，无法将 .svg 印章栅格化；请直接选择透明底 .png 印章。");
	}
}
