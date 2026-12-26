using System.IO;
using System.Windows;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using SealMark.Core;
using Windows.Data.Pdf;
using Windows.Storage;
using Windows.Storage.Streams;

namespace SealMark.Studio.Services;

public sealed record RenderedPdfPage(
	BitmapSource Image,
	int PageIndex,
	int PageCount,
	double PageWidthMm,
	double PageHeightMm);

public sealed class PdfPreviewService {
	private PdfDocument? LoadedDoc;
	private string LoadedPath = "";

	public int PageCount {
		get {
			return LoadedDoc == null ? 0 : (int)LoadedDoc.PageCount;
		}
	}

	public async Task<int> LoadFileAsync(string pdf_path) {
		string full_path = Path.GetFullPath(pdf_path);
		StorageFile storage_file = await StorageFile.GetFileFromPathAsync(full_path);
		LoadedDoc = await PdfDocument.LoadFromFileAsync(storage_file);
		LoadedPath = full_path;
		return (int)LoadedDoc.PageCount;
	}

	public string GetLoadedPath() {
		return LoadedPath;
	}

	public async Task<RenderedPdfPage> RenderPageAsync(int zero_based_index, uint target_dpi = 160) {
		if (LoadedDoc == null) {
			throw new InvalidOperationException("尚未加载 PDF 文件。");
		}
		int clamped = Math.Clamp(zero_based_index, 0, (int)LoadedDoc.PageCount - 1);
		using PdfPage page = LoadedDoc.GetPage((uint)clamped);

		// WinRT PdfPage.Size 单位为 96 DPI 设备无关像素 (DIPs)
		double width_mm = page.Size.Width * 25.4 / 96.0;
		double height_mm = page.Size.Height * 25.4 / 96.0;
		uint render_width = (uint)Math.Max(600, Math.Round(page.Size.Width * target_dpi / 96.0));

		using var mem_stream = new InMemoryRandomAccessStream();
		var options = new PdfPageRenderOptions {
			DestinationWidth = render_width
		};
		await page.RenderToStreamAsync(mem_stream, options);
		mem_stream.Seek(0);

		using Stream net_stream = mem_stream.AsStreamForRead();
		var bitmap = new BitmapImage();
		bitmap.BeginInit();
		bitmap.CacheOption = BitmapCacheOption.OnLoad;
		bitmap.StreamSource = net_stream;
		bitmap.EndInit();
		bitmap.Freeze();

		return new RenderedPdfPage(bitmap, clamped, (int)LoadedDoc.PageCount, width_mm, height_mm);
	}

	public static BitmapSource SealImageToBitmap(SealImage seal_image) {
		int width = seal_image.Width;
		int height = seal_image.Height;
		int stride = width * 4;
		byte[] bgra = new byte[height * stride];
		byte[] rgb = seal_image.Rgb;
		byte[]? alpha = seal_image.Alpha;

		for (int i = 0; i < (width * height); i++) {
			int src = i * 3;
			int dst = i * 4;
			byte a = alpha != null ? alpha[i] : (byte)255;
			// WPF Pbgra32 使用预乘透明通道，避免边缘黑边
			bgra[dst] = (byte)((rgb[src + 2] * a + 127) / 255);
			bgra[dst + 1] = (byte)((rgb[src + 1] * a + 127) / 255);
			bgra[dst + 2] = (byte)((rgb[src] * a + 127) / 255);
			bgra[dst + 3] = a;
		}

		var wb = new WriteableBitmap(width, height, 96, 96, PixelFormats.Pbgra32, null);
		wb.WritePixels(new Int32Rect(0, 0, width, height), bgra, stride, 0);
		wb.Freeze();
		return wb;
	}
}
