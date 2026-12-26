using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Text;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using Microsoft.Win32;
using SealMark.Core;
using SealMark.Core.Crypto;
using SealMark.Core.Pdf;
using SealMark.Studio.Services;

namespace SealMark.Studio;

public partial class MainWindow : Window {
	private readonly StudioSettings Settings;
	private readonly PdfPreviewService Preview = new();
	private readonly SealEngine Engine = new();

	private LoadedSealAsset? ActiveSeal;
	private byte[]? SignPdfBytes;
	private string SignPdfPath = "";
	private string LastSignedOutputPath = "";
	private RenderedPdfPage? CurrentRenderedPage;
	private IReadOnlyList<SealCandidate> Candidates = [];

	private double StampLeftMm = 161;
	private double StampTopMm = 245;
	private double PageDisplayWidthPx = 420;
	private double PageDisplayHeightPx = 594;
	private bool IsDraggingSeal;
	private Point DragStartMouse;
	private double DragStartLeftMm;
	private double DragStartTopMm;
	private bool SuppressControlSync;

	public MainWindow() {
		InitializeComponent();
		Settings = StudioSettings.Load();
		App.ApplyTheme(Settings.IsDarkTheme);
		UpdateThemeButtonLabel();

		IssuerInput.Text = Settings.DefaultIssuer;
		DocTypeInput.Text = Settings.DefaultDocType;

		SuppressControlSync = true;
		SizeSlider.Value = Math.Clamp(Settings.DefaultSizeMm, SizeSlider.Minimum, SizeSlider.Maximum);
		AngleSlider.Value = Math.Clamp(Settings.DefaultAngleDeg, AngleSlider.Minimum, AngleSlider.Maximum);
		WatermarkCheckBox.IsChecked = Settings.DefaultWatermarkEnabled;
		WmOpacitySlider.Value = Math.Clamp(Settings.DefaultWatermarkOpacity * 100.0, WmOpacitySlider.Minimum, WmOpacitySlider.Maximum);
		WmSizeSlider.Value = Math.Clamp(Settings.DefaultWatermarkSizeMm, WmSizeSlider.Minimum, WmSizeSlider.Maximum);
		WmAngleSlider.Value = Math.Clamp(Settings.DefaultWatermarkAngleDeg, WmAngleSlider.Minimum, WmAngleSlider.Maximum);
		SuppressControlSync = false;

		SyncAllNumericBoxes();
		WatermarkParamsPanel.Visibility = WatermarkCheckBox.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
		RefreshVaultUi();

		Loaded += async (_, _) => {
			if (!string.IsNullOrWhiteSpace(Settings.DefaultSealPath) && File.Exists(Settings.DefaultSealPath)) {
				await LoadSealFromPathAsync(Settings.DefaultSealPath, save_as_default: false);
			}
		};
	}

	private void UpdateThemeButtonLabel() {
		ThemeToggleButton.Content = Settings.IsDarkTheme ? "☀ 浅色模式（Light）" : "☾ 深色模式（Dark）";
	}

	private void ThemeToggleButton_Click(object sender, RoutedEventArgs e) {
		Settings.IsDarkTheme = !Settings.IsDarkTheme;
		App.ApplyTheme(Settings.IsDarkTheme);
		UpdateThemeButtonLabel();
		Settings.Save();
	}

	private void NavTab_Checked(object sender, RoutedEventArgs e) {
		if (!IsLoaded) {
			return;
		}
		SignView.Visibility = NavSignTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
		VerifyView.Visibility = NavVerifyTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
		VaultView.Visibility = NavVaultTab.IsChecked == true ? Visibility.Visible : Visibility.Collapsed;
	}

	private void SignMode_Checked(object sender, RoutedEventArgs e) {
		if (!IsLoaded) {
			return;
		}
		RefreshSignModeVisuals();
	}

	private void RefreshSignModeVisuals() {
		bool is_stamp = ModeStampRadio.IsChecked == true;
		StampControlsGroup.Visibility = is_stamp ? Visibility.Visible : Visibility.Collapsed;

		if (SignPdfBytes == null) {
			SignEmptyHint.Visibility = Visibility.Visible;
			PdfRenderCanvas.Visibility = Visibility.Collapsed;
			InPlaceOverlayPanel.Visibility = Visibility.Collapsed;
			return;
		}

		SignEmptyHint.Visibility = Visibility.Collapsed;
		if (is_stamp) {
			PdfRenderCanvas.Visibility = Visibility.Visible;
			InPlaceOverlayPanel.Visibility = Visibility.Collapsed;
			DraggableSealBox.Visibility = ActiveSeal != null ? Visibility.Visible : Visibility.Collapsed;
			WatermarkPreviewImage.Visibility = ((ActiveSeal != null) && (WatermarkCheckBox.IsChecked == true))
				? Visibility.Visible
				: Visibility.Collapsed;
			CanvasHintText.Text = "拖动印章定位 · 滚轮调大小";
			LayoutPreviewStage();
		}
		else {
			PdfRenderCanvas.Visibility = Visibility.Collapsed;
			InPlaceOverlayPanel.Visibility = Visibility.Visible;
			CanvasHintText.Text = "原位模式不新增图层，直接隐写至已有印章";
		}
	}

	private void Window_DragOver(object sender, DragEventArgs e) {
		if (e.Data.GetDataPresent(DataFormats.FileDrop)) {
			e.Effects = DragDropEffects.Copy;
		}
		else {
			e.Effects = DragDropEffects.None;
		}
		e.Handled = true;
	}

	private async void Window_Drop(object sender, DragEventArgs e) {
		if (!e.Data.GetDataPresent(DataFormats.FileDrop)) {
			return;
		}
		if (e.Data.GetData(DataFormats.FileDrop) is not string[] files || (files.Length == 0)) {
			return;
		}
		string first = files[0];
		string ext = Path.GetExtension(first).ToLowerInvariant();

		if (ext == ".pdf") {
			if (NavVerifyTab.IsChecked == true) {
				await RunVerificationAsync(first);
			}
			else {
				NavSignTab.IsChecked = true;
				await LoadSignPdfAsync(first);
			}
		}
		else if ((ext == ".pem") && (NavVaultTab.IsChecked == true)) {
			ImportTrustedPemFile(first);
		}
		else if ((ext is ".png" or ".svg") && (NavVaultTab.IsChecked == true || NavSignTab.IsChecked == true)) {
			await LoadSealFromPathAsync(first, save_as_default: true);
		}
	}

	private async void OpenSignPdf_Click(object sender, RoutedEventArgs e) {
		var dlg = new OpenFileDialog {
			Title = "选择要签发或盖章的 PDF 文件",
			Filter = "PDF 文档 (*.pdf)|*.pdf"
		};
		if (dlg.ShowDialog() == true) {
			await LoadSignPdfAsync(dlg.FileName);
		}
	}

	private async Task LoadSignPdfAsync(string pdf_path) {
		try {
			SignPdfPath = Path.GetFullPath(pdf_path);
			SignPdfBytes = await File.ReadAllBytesAsync(SignPdfPath);
			SignPdfFileLabel.Text = Path.GetFileName(SignPdfPath);
			SignResultCard.Visibility = Visibility.Collapsed;

			int page_count = await Preview.LoadFileAsync(SignPdfPath);
			Candidates = await Task.Run(() => Engine.ListCandidates(SignPdfBytes));
			PopulateCandidatesUi();

			await RenderPreviewPageAsync(page_count - 1, reset_seal_position: true);

			if (Candidates.Any(c => c.HasMask && (c.Image.Width == c.Image.Height) && (c.Image.Width >= 256))) {
				CanvasHintText.Text = "检测到已有无损印章，也可切至「原位隐写」";
			}
			RefreshSignModeVisuals();
		}
		catch (Exception err) {
			MessageBox.Show($"加载 PDF 失败：{err.Message}", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void PopulateCandidatesUi() {
		InPlaceCandidateCombo.Items.Clear();
		if (Candidates.Count == 0) {
			InPlaceSummaryText.Text = "未在此 PDF 中检测到满足容量的无损 Flate RGB 印章图像，请使用「直接盖章 (Stamp)」模式。";
			InPlaceCandidateImage.Source = null;
			return;
		}

		foreach (SealCandidate c in Candidates) {
			string mask_tag = c.HasMask ? "透明蒙版" : "无蒙版";
			InPlaceCandidateCombo.Items.Add($"Object #{c.ObjectNumber} · {c.Image.Width}×{c.Image.Height} ({mask_tag})");
		}
		InPlaceCandidateCombo.SelectedIndex = 0;
		InPlaceSummaryText.Text = $"共检测到 {Candidates.Count} 个可用无损印章对象，已自动选中最优印章作为隐写载体：";
	}

	private void InPlaceCandidateCombo_SelectionChanged(object sender, SelectionChangedEventArgs e) {
		int idx = InPlaceCandidateCombo.SelectedIndex;
		if ((idx >= 0) && (idx < Candidates.Count)) {
			InPlaceCandidateImage.Source = PdfPreviewService.SealImageToBitmap(Candidates[idx].Image);
		}
	}

	private async Task RenderPreviewPageAsync(int page_index, bool reset_seal_position) {
		if (Preview.PageCount <= 0) {
			return;
		}
		RenderedPdfPage rendered = await Preview.RenderPageAsync(page_index);
		CurrentRenderedPage = rendered;
		PdfPageImage.Source = rendered.Image;
		PageIndicatorText.Text = $"第 {rendered.PageIndex + 1} / {rendered.PageCount} 页";
		PrevPageBtn.IsEnabled = rendered.PageIndex > 0;
		NextPageBtn.IsEnabled = rendered.PageIndex < (rendered.PageCount - 1);
		LastPageBtn.IsEnabled = rendered.PageIndex < (rendered.PageCount - 1);

		if (reset_seal_position) {
			ResetSealToBottomRight();
		}
		else {
			ClampSealPosition();
		}
		LayoutPreviewStage();
	}

	private void ResetSealToBottomRight() {
		if (CurrentRenderedPage == null) {
			return;
		}
		double size_w = SizeSlider.Value;
		double size_h = GetSealHeightMm(size_w);
		StampLeftMm = Math.Max(0, CurrentRenderedPage.PageWidthMm - 15.0 - size_w);
		StampTopMm = Math.Max(0, CurrentRenderedPage.PageHeightMm - 18.0 - size_h);
		ClampSealPosition();
	}

	private double GetSealHeightMm(double width_mm) {
		if ((ActiveSeal == null) || (ActiveSeal.Image.Width <= 0)) {
			return width_mm;
		}
		return width_mm * ActiveSeal.Image.Height / ActiveSeal.Image.Width;
	}

	private void ClampSealPosition() {
		if (CurrentRenderedPage == null) {
			return;
		}
		double size_w = SizeSlider.Value;
		double size_h = GetSealHeightMm(size_w);
		StampLeftMm = Math.Clamp(StampLeftMm, 0, Math.Max(0, CurrentRenderedPage.PageWidthMm - size_w));
		StampTopMm = Math.Clamp(StampTopMm, 0, Math.Max(0, CurrentRenderedPage.PageHeightMm - size_h));
	}

	private void SyncAllNumericBoxes() {
		SuppressControlSync = true;
		SizeInputBox.Text = SizeSlider.Value.ToString("F1", CultureInfo.InvariantCulture);
		AngleInputBox.Text = AngleSlider.Value.ToString("F1", CultureInfo.InvariantCulture);
		WmOpacityInputBox.Text = WmOpacitySlider.Value.ToString("F1", CultureInfo.InvariantCulture);
		WmSizeInputBox.Text = WmSizeSlider.Value.ToString("F1", CultureInfo.InvariantCulture);
		WmAngleInputBox.Text = WmAngleSlider.Value.ToString("F1", CultureInfo.InvariantCulture);
		SyncCoordBoxes();
		SuppressControlSync = false;
	}

	private void SyncCoordBoxes() {
		if (CurrentRenderedPage == null) {
			return;
		}
		double seal_h_mm = GetSealHeightMm(SizeSlider.Value);
		double pdf_y_mm = Math.Max(0, CurrentRenderedPage.PageHeightMm - StampTopMm - seal_h_mm);
		if (!CoordXInputBox.IsKeyboardFocused) {
			CoordXInputBox.Text = StampLeftMm.ToString("F1", CultureInfo.InvariantCulture);
		}
		if (!CoordYInputBox.IsKeyboardFocused) {
			CoordYInputBox.Text = pdf_y_mm.ToString("F1", CultureInfo.InvariantCulture);
		}
		PageDimReadoutText.Text = $"页面尺寸：{CurrentRenderedPage.PageWidthMm:F1} × {CurrentRenderedPage.PageHeightMm:F1} mm（原点左下角）";
	}

	private void LayoutPreviewStage() {
		if ((CurrentRenderedPage == null) || (PreviewStageBorder.ActualWidth < 40) || (PreviewStageBorder.ActualHeight < 40)) {
			return;
		}
		double avail_w = PreviewStageBorder.ActualWidth - 36;
		double avail_h = PreviewStageBorder.ActualHeight - 36;
		double page_ratio = CurrentRenderedPage.PageWidthMm / CurrentRenderedPage.PageHeightMm;

		if ((avail_w / avail_h) > page_ratio) {
			PageDisplayHeightPx = avail_h;
			PageDisplayWidthPx = avail_h * page_ratio;
		}
		else {
			PageDisplayWidthPx = avail_w;
			PageDisplayHeightPx = avail_w / page_ratio;
		}

		PdfRenderCanvas.Width = PageDisplayWidthPx;
		PdfRenderCanvas.Height = PageDisplayHeightPx;
		PdfPageFrame.Width = PageDisplayWidthPx;
		PdfPageFrame.Height = PageDisplayHeightPx;
		Canvas.SetLeft(PdfPageFrame, 0);
		Canvas.SetTop(PdfPageFrame, 0);

		double px_per_mm = PageDisplayWidthPx / CurrentRenderedPage.PageWidthMm;

		// 1. 布局正式印章
		double seal_w_mm = SizeSlider.Value;
		double seal_h_mm = GetSealHeightMm(seal_w_mm);
		ClampSealPosition();
		DraggableSealBox.Width = seal_w_mm * px_per_mm;
		DraggableSealBox.Height = seal_h_mm * px_per_mm;
		Canvas.SetLeft(DraggableSealBox, StampLeftMm * px_per_mm);
		Canvas.SetTop(DraggableSealBox, StampTopMm * px_per_mm);
		SealPreviewRotate.Angle = -AngleSlider.Value;

		// 2. 布局居中每页浅水印预览
		bool show_wm = (ModeStampRadio.IsChecked == true) && (ActiveSeal != null) && (WatermarkCheckBox.IsChecked == true);
		WatermarkPreviewImage.Visibility = show_wm ? Visibility.Visible : Visibility.Collapsed;
		if (show_wm) {
			double wm_w_mm = WmSizeSlider.Value;
			double wm_h_mm = GetSealHeightMm(wm_w_mm);
			double wm_w_px = wm_w_mm * px_per_mm;
			double wm_h_px = wm_h_mm * px_per_mm;
			WatermarkPreviewImage.Width = wm_w_px;
			WatermarkPreviewImage.Height = wm_h_px;
			Canvas.SetLeft(WatermarkPreviewImage, (PageDisplayWidthPx - wm_w_px) / 2.0);
			Canvas.SetTop(WatermarkPreviewImage, (PageDisplayHeightPx - wm_h_px) / 2.0);
			WatermarkPreviewImage.Opacity = Math.Clamp(WmOpacitySlider.Value / 100.0, 0.01, 0.50);
			WatermarkPreviewRotate.Angle = -WmAngleSlider.Value;
		}

		SyncCoordBoxes();
	}

	private void PreviewStageBorder_SizeChanged(object sender, SizeChangedEventArgs e) {
		LayoutPreviewStage();
	}

	private void StampSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) {
		if (!IsLoaded || SuppressControlSync) {
			return;
		}
		Settings.DefaultSizeMm = SizeSlider.Value;
		Settings.DefaultAngleDeg = AngleSlider.Value;
		SyncAllNumericBoxes();
		LayoutPreviewStage();
	}

	private void WatermarkCheckBox_Changed(object sender, RoutedEventArgs e) {
		if (!IsLoaded || SuppressControlSync) {
			return;
		}
		bool enabled = WatermarkCheckBox.IsChecked == true;
		WatermarkParamsPanel.Visibility = enabled ? Visibility.Visible : Visibility.Collapsed;
		Settings.DefaultWatermarkEnabled = enabled;
		Settings.Save();
		LayoutPreviewStage();
	}

	private void WatermarkSlider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e) {
		if (!IsLoaded || SuppressControlSync) {
			return;
		}
		Settings.DefaultWatermarkOpacity = WmOpacitySlider.Value / 100.0;
		Settings.DefaultWatermarkSizeMm = WmSizeSlider.Value;
		Settings.DefaultWatermarkAngleDeg = WmAngleSlider.Value;
		SyncAllNumericBoxes();
		LayoutPreviewStage();
	}

	private void NumericBox_KeyDown(object sender, KeyEventArgs e) {
		if (e.Key == Key.Enter) {
			if (sender == SizeInputBox) {
				ApplySizeInput();
			}
			else if (sender == AngleInputBox) {
				ApplyAngleInput();
			}
			else if ((sender == CoordXInputBox) || (sender == CoordYInputBox)) {
				ApplyCoordInputs();
			}
			else {
				ApplyWatermarkInputs();
			}
			Keyboard.ClearFocus();
			e.Handled = true;
		}
	}

	private void SizeInputBox_LostFocus(object sender, RoutedEventArgs e) {
		ApplySizeInput();
	}

	private void AngleInputBox_LostFocus(object sender, RoutedEventArgs e) {
		ApplyAngleInput();
	}

	private void CoordInputBox_LostFocus(object sender, RoutedEventArgs e) {
		ApplyCoordInputs();
	}

	private void WmInputBox_LostFocus(object sender, RoutedEventArgs e) {
		ApplyWatermarkInputs();
	}

	private void ApplySizeInput() {
		if (double.TryParse(SizeInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val)) {
			SizeSlider.Value = Math.Clamp(val, SizeSlider.Minimum, SizeSlider.Maximum);
		}
		SyncAllNumericBoxes();
		LayoutPreviewStage();
	}

	private void ApplyAngleInput() {
		if (double.TryParse(AngleInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double val)) {
			AngleSlider.Value = Math.Clamp(val, AngleSlider.Minimum, AngleSlider.Maximum);
		}
		SyncAllNumericBoxes();
		LayoutPreviewStage();
	}

	private void ApplyCoordInputs() {
		if (CurrentRenderedPage == null) {
			return;
		}
		if (double.TryParse(CoordXInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double x_mm)) {
			StampLeftMm = x_mm;
		}
		if (double.TryParse(CoordYInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double y_mm)) {
			double seal_h_mm = GetSealHeightMm(SizeSlider.Value);
			StampTopMm = CurrentRenderedPage.PageHeightMm - seal_h_mm - y_mm;
		}
		ClampSealPosition();
		LayoutPreviewStage();
	}

	private void ApplyWatermarkInputs() {
		if (double.TryParse(WmOpacityInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double op)) {
			WmOpacitySlider.Value = Math.Clamp(op, WmOpacitySlider.Minimum, WmOpacitySlider.Maximum);
		}
		if (double.TryParse(WmSizeInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double sz)) {
			WmSizeSlider.Value = Math.Clamp(sz, WmSizeSlider.Minimum, WmSizeSlider.Maximum);
		}
		if (double.TryParse(WmAngleInputBox.Text.Trim(), NumberStyles.Float, CultureInfo.InvariantCulture, out double ang)) {
			WmAngleSlider.Value = Math.Clamp(ang, WmAngleSlider.Minimum, WmAngleSlider.Maximum);
		}
		SyncAllNumericBoxes();
		LayoutPreviewStage();
	}

	private void ResetSealPosition_Click(object sender, RoutedEventArgs e) {
		ResetSealToBottomRight();
		LayoutPreviewStage();
	}

	private void DraggableSealBox_MouseLeftButtonDown(object sender, MouseButtonEventArgs e) {
		if (CurrentRenderedPage == null) {
			return;
		}
		IsDraggingSeal = true;
		DragStartMouse = e.GetPosition(PdfRenderCanvas);
		DragStartLeftMm = StampLeftMm;
		DragStartTopMm = StampTopMm;
		DraggableSealBox.CaptureMouse();
		e.Handled = true;
	}

	private void DraggableSealBox_MouseMove(object sender, MouseEventArgs e) {
		if (!IsDraggingSeal || (CurrentRenderedPage == null) || (PageDisplayWidthPx <= 0)) {
			return;
		}
		Point now = e.GetPosition(PdfRenderCanvas);
		double mm_per_px = CurrentRenderedPage.PageWidthMm / PageDisplayWidthPx;
		StampLeftMm = DragStartLeftMm + (now.X - DragStartMouse.X) * mm_per_px;
		StampTopMm = DragStartTopMm + (now.Y - DragStartMouse.Y) * mm_per_px;
		LayoutPreviewStage();
	}

	private void DraggableSealBox_MouseLeftButtonUp(object sender, MouseButtonEventArgs e) {
		if (IsDraggingSeal) {
			IsDraggingSeal = false;
			DraggableSealBox.ReleaseMouseCapture();
			e.Handled = true;
		}
	}

	private void PdfRenderCanvas_MouseWheel(object sender, MouseWheelEventArgs e) {
		if (ModeStampRadio.IsChecked != true) {
			return;
		}
		double delta = e.Delta > 0 ? 1.5 : -1.5;
		SizeSlider.Value = Math.Clamp(SizeSlider.Value + delta, SizeSlider.Minimum, SizeSlider.Maximum);
		e.Handled = true;
	}

	private async void PrevPageBtn_Click(object sender, RoutedEventArgs e) {
		if (CurrentRenderedPage != null) {
			await RenderPreviewPageAsync(CurrentRenderedPage.PageIndex - 1, reset_seal_position: false);
		}
	}

	private async void NextPageBtn_Click(object sender, RoutedEventArgs e) {
		if (CurrentRenderedPage != null) {
			await RenderPreviewPageAsync(CurrentRenderedPage.PageIndex + 1, reset_seal_position: false);
		}
	}

	private async void LastPageBtn_Click(object sender, RoutedEventArgs e) {
		if (Preview.PageCount > 0) {
			await RenderPreviewPageAsync(Preview.PageCount - 1, reset_seal_position: false);
		}
	}

	private async void ExecuteSignButton_Click(object sender, RoutedEventArgs e) {
		if (SignPdfBytes == null) {
			MessageBox.Show("请先打开或拖入一份 PDF 文件。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		if (string.IsNullOrWhiteSpace(Settings.DefaultPrivateKeyPath) || !File.Exists(Settings.DefaultPrivateKeyPath)) {
			MessageBox.Show("尚未配置有效的 ML-DSA-65 私钥，请先在「密钥与印章库」中生成或选择私钥。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
			NavVaultTab.IsChecked = true;
			return;
		}

		bool is_stamp = ModeStampRadio.IsChecked == true;
		if (is_stamp && (ActiveSeal == null)) {
			MessageBox.Show("直接盖章模式需要先在「密钥与印章库」中选择一枚默认印章（.png / .svg）。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
			NavVaultTab.IsChecked = true;
			return;
		}
		if (!is_stamp && (Candidates.Count == 0)) {
			MessageBox.Show("该 PDF 不包含可直接原位隐写的无损印章，请切换至「直接盖章 (Stamp)」模式。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		var claims = new Dictionary<string, string>(StringComparer.Ordinal);
		foreach (string raw_line in ClaimsInput.Text.Split('\n')) {
			string line = raw_line.Trim();
			if (string.IsNullOrEmpty(line)) {
				continue;
			}
			int sep = line.IndexOf('=');
			if (sep <= 0) {
				MessageBox.Show($"Claims 格式错误：「{line}」，每行须为 key=value。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
				return;
			}
			claims[line[..sep].Trim()] = line[(sep + 1)..].Trim();
		}

		string default_out = Path.Combine(
			Path.GetDirectoryName(SignPdfPath)!,
			$"{Path.GetFileNameWithoutExtension(SignPdfPath)}.signed.pdf");
		var save_dlg = new SaveFileDialog {
			Title = "保存已签发 PDF",
			Filter = "PDF 文档 (*.pdf)|*.pdf",
			FileName = Path.GetFileName(default_out),
			InitialDirectory = Path.GetDirectoryName(default_out)
		};
		if (save_dlg.ShowDialog() != true) {
			return;
		}

		string issuer = IssuerInput.Text.Trim();
		string doc_type = string.IsNullOrWhiteSpace(DocTypeInput.Text) ? "document" : DocTypeInput.Text.Trim();
		string doc_id = string.IsNullOrWhiteSpace(DocIdInput.Text)
			? $"SM-{DateTime.UtcNow:yyyyMMdd-HHmmss}"
			: DocIdInput.Text.Trim();

		Settings.DefaultIssuer = issuer;
		Settings.DefaultDocType = doc_type;
		Settings.Save();

		ExecuteSignButton.IsEnabled = false;
		ExecuteSignButton.Content = "正在执行 ML-DSA-65 后量子隐写签发…";
		try {
			byte[] source_pdf = SignPdfBytes;
			string priv_pem = await File.ReadAllTextAsync(Settings.DefaultPrivateKeyPath, Encoding.UTF8);
			var meta = new SealMetadata(doc_id, doc_type, issuer, DateTime.UtcNow.ToString("yyyy-MM-dd'T'HH:mm:ss'Z'", CultureInfo.InvariantCulture), claims);

			int? selected_obj = (!is_stamp && (InPlaceCandidateCombo.SelectedIndex >= 0))
				? Candidates[InPlaceCandidateCombo.SelectedIndex].ObjectNumber
				: null;

			StampOptions? stamp_opt = null;
			if (is_stamp && (CurrentRenderedPage != null)) {
				double seal_h_mm = GetSealHeightMm(SizeSlider.Value);
				double pdf_y_mm = Math.Max(0, CurrentRenderedPage.PageHeightMm - StampTopMm - seal_h_mm);
				stamp_opt = new StampOptions {
					Page = CurrentRenderedPage.PageIndex + 1,
					Xmm = StampLeftMm,
					Ymm = pdf_y_mm,
					SizeMm = SizeSlider.Value,
					AngleDeg = AngleSlider.Value,
					EnableWatermark = WatermarkCheckBox.IsChecked == true,
					WatermarkOpacity = WmOpacitySlider.Value / 100.0,
					WatermarkSizeMm = WmSizeSlider.Value,
					WatermarkAngleDeg = WmAngleSlider.Value
				};
			}

			(byte[] signed_pdf, Verification self_check) = await Task.Run(() => {
				using SigningKey key = MlDsa65.ImportPrivatePem(priv_pem);
				byte[] output = is_stamp
					? Engine.StampPdf(source_pdf, ActiveSeal!.PngBytes, key, meta, stamp_opt)
					: Engine.SignInPlace(source_pdf, key, meta, selected_obj);
				var trust = new TrustStore();
				trust.Add(key.PublicKey);
				Verification verify = Engine.VerifyPdf(output, trust);
				return (output, verify);
			});

			if (!self_check.Valid) {
				throw new InvalidDataException($"签发后内部自检未通过：{self_check.Reason}");
			}

			await File.WriteAllBytesAsync(save_dlg.FileName, signed_pdf);
			LastSignedOutputPath = save_dlg.FileName;

			SealInspection seal = self_check.Seal!;
			string wm_tag = (stamp_opt?.EnableWatermark == true) ? " · 含全页浅水印" : "";
			SignResultCard.Background = (Brush)FindResource("StatusOkBgBrush");
			SignResultTitle.Foreground = (Brush)FindResource("StatusOkTextBrush");
			SignResultTitle.Text = $"✓ 后量子隐写签发成功{wm_tag}";
			SignResultDetail.Text = $"文件：{Path.GetFileName(LastSignedOutputPath)}\n算法：ML-DSA-65 · kid={seal.Kid}\nLSB：{seal.Payload.Data.Length * 8}/{seal.Payload.Capacity} ({seal.Payload.Utilization:P2})";
			SignResultCard.Visibility = Visibility.Visible;
		}
		catch (Exception err) {
			SignResultCard.Background = (Brush)FindResource("StatusErrBgBrush");
			SignResultTitle.Foreground = (Brush)FindResource("StatusErrTextBrush");
			SignResultTitle.Text = "✕ 签发失败";
			SignResultDetail.Text = err.Message;
			SignResultCard.Visibility = Visibility.Visible;
		}
		finally {
			ExecuteSignButton.IsEnabled = true;
			ExecuteSignButton.Content = "签发并保存 PDF（ML-DSA-65）";
		}
	}

	private void RevealOutputBtn_Click(object sender, RoutedEventArgs e) {
		if (!string.IsNullOrWhiteSpace(LastSignedOutputPath) && File.Exists(LastSignedOutputPath)) {
			Process.Start("explorer.exe", $"/select,\"{LastSignedOutputPath}\"");
		}
	}

	private async void SendToVerifyBtn_Click(object sender, RoutedEventArgs e) {
		if (!string.IsNullOrWhiteSpace(LastSignedOutputPath) && File.Exists(LastSignedOutputPath)) {
			NavVerifyTab.IsChecked = true;
			await RunVerificationAsync(LastSignedOutputPath);
		}
	}

	// =========================================================================
	// 视图 2：公钥验真台
	// =========================================================================
	private async void OpenVerifyPdf_Click(object sender, RoutedEventArgs e) {
		var dlg = new OpenFileDialog {
			Title = "选择待验真的 PDF 文件",
			Filter = "PDF 文档 (*.pdf)|*.pdf"
		};
		if (dlg.ShowDialog() == true) {
			await RunVerificationAsync(dlg.FileName);
		}
	}

	private async Task RunVerificationAsync(string pdf_path) {
		try {
			byte[] pdf_bytes = await File.ReadAllBytesAsync(pdf_path);
			TrustStore trust = Settings.BuildTrustStore();
			Verification result = await Task.Run(() => Engine.VerifyPdf(pdf_bytes, trust));

			VerifyEmptyHint.Visibility = Visibility.Collapsed;
			VerifyResultPanel.Visibility = Visibility.Visible;
			VerifyDetailsStack.Children.Clear();

			if (result.Valid) {
				VerifyVerdictBanner.Background = (Brush)FindResource("StatusOkBgBrush");
				VerifyVerdictTitle.Foreground = (Brush)FindResource("StatusOkTextBrush");
				VerifyVerdictTitle.Text = "✓ 公钥验真通过 · 原件完整";
				VerifyVerdictReason.Text = "已从 Logo 印章无损提取肉眼不可见的 ML-DSA-65 后量子签名，整份 PDF 内容与印章均未被篡改。";
			}
			else {
				VerifyVerdictBanner.Background = (Brush)FindResource("StatusErrBgBrush");
				VerifyVerdictTitle.Foreground = (Brush)FindResource("StatusErrTextBrush");
				VerifyVerdictTitle.Text = "✕ 验真未通过";
				VerifyVerdictReason.Text = result.Reason;
			}

			AddDetailRow("待验文件", Path.GetFileName(pdf_path));

			if (result.Seal != null) {
				SealInspection seal = result.Seal;
				VerifiedSealImage.Source = PdfPreviewService.SealImageToBitmap(seal.Image);
				string mode = seal.Payload.FullCanvas ? "全画布回退" : "仅可见像素 (Alpha≥16)";
				VerifiedSealStats.Text = $"尺寸：{seal.Image.Width}×{seal.Image.Height} 无损 RGB\nLSB 占用：{seal.Payload.Data.Length * 8}/{seal.Payload.Capacity} ({seal.Payload.Utilization:P2})\n分布策略：{mode}";

				TrustedKeyEntry? matched = Settings.TrustedKeys.FirstOrDefault(k => string.Equals(k.Kid, seal.Kid, StringComparison.OrdinalIgnoreCase));
				AddDetailRow("签名算法", $"{seal.Algorithm}（NIST FIPS 204 后量子）");
				AddDetailRow("公钥指纹 (kid)", matched != null ? $"{seal.Kid}（已匹配：{matched.Label}）" : seal.Kid);
				AddDetailRow("签发机构", string.IsNullOrWhiteSpace(seal.Metadata.Issuer) ? "（未填写）" : seal.Metadata.Issuer);
				AddDetailRow("文档编号", seal.Metadata.DocId);
				AddDetailRow("文档类型", seal.Metadata.DocType);
				AddDetailRow("签发时间 (UTC)", seal.Metadata.IssuedAt);
				if (seal.Metadata.Claims.Count > 0) {
					string claims_str = string.Join("；", seal.Metadata.Claims.Select(kv => $"{kv.Key}={kv.Value}"));
					AddDetailRow("附加声明", claims_str);
				}
				AddDetailRow("整文件 SHA3-512", seal.Sha3);
			}
			else {
				VerifiedSealImage.Source = null;
				VerifiedSealStats.Text = "未在 PDF 中提取到合法的 IMSL-v1 隐写印章载荷。";
			}
		}
		catch (Exception err) {
			MessageBox.Show($"验真过程发生错误：{err.Message}", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void AddDetailRow(string label, string value) {
		var row = new StackPanel { Margin = new Thickness(0, 0, 0, 8) };
		row.Children.Add(new TextBlock {
			Text = label,
			FontSize = 11.5,
			Foreground = (Brush)FindResource("TextMutedBrush")
		});
		row.Children.Add(new TextBlock {
			Text = value,
			FontSize = 12.5,
			FontFamily = new FontFamily("Consolas, Segoe UI, Microsoft YaHei UI"),
			TextWrapping = TextWrapping.Wrap,
			Margin = new Thickness(0, 2, 0, 0)
		});
		VerifyDetailsStack.Children.Add(row);
	}

	// =========================================================================
	// 视图 3：密钥与印章库
	// =========================================================================
	private void RefreshVaultUi() {
		VaultPrivateKeyBox.Text = Settings.DefaultPrivateKeyPath;
		VaultSealPathBox.Text = Settings.DefaultSealPath;
		TrustedKeysList.ItemsSource = null;
		TrustedKeysList.ItemsSource = Settings.TrustedKeys;

		if (!string.IsNullOrWhiteSpace(Settings.DefaultPrivateKeyPath) && File.Exists(Settings.DefaultPrivateKeyPath)) {
			try {
				using SigningKey key = MlDsa65.ImportPrivatePem(File.ReadAllText(Settings.DefaultPrivateKeyPath, Encoding.UTF8));
				string kid = new TrustStore().Add(key.PublicKey);
				KeyStatusCard.Background = (Brush)FindResource("StatusOkBgBrush");
				KeyStatusTitle.Foreground = (Brush)FindResource("StatusOkTextBrush");
				KeyStatusTitle.Text = "● ML-DSA-65 私钥就绪";
				KeyStatusSub.Text = $"kid: {kid}";
				VaultOwnKidText.Text = $"当前私钥对应 kid: {kid}";
				return;
			}
			catch {
				// 回退至警告态
			}
		}

		KeyStatusCard.Background = (Brush)FindResource("StatusWarnBgBrush");
		KeyStatusTitle.Foreground = (Brush)FindResource("StatusWarnTextBrush");
		KeyStatusTitle.Text = "○ 尚未配置签发私钥";
		KeyStatusSub.Text = "点击「密钥与印章库」生成或导入";
		VaultOwnKidText.Text = "尚未加载有效私钥";
	}

	private async Task LoadSealFromPathAsync(string path, bool save_as_default) {
		try {
			VaultSealPathBox.Text = $"正在无损载入印章：{Path.GetFileName(path)}…";
			(string full_path, byte[] png_bytes, SealImage seal_image) = await Task.Run(() => SealAssetLoader.LoadRaw(path));
			var preview = PdfPreviewService.SealImageToBitmap(seal_image);
			ActiveSeal = new LoadedSealAsset(full_path, png_bytes, seal_image, preview);
			VaultSealPreview.Source = ActiveSeal.PreviewBitmap;
			DraggableSealImage.Source = ActiveSeal.PreviewBitmap;
			WatermarkPreviewImage.Source = ActiveSeal.PreviewBitmap;
			if (save_as_default) {
				Settings.DefaultSealPath = ActiveSeal.SourcePath;
				Settings.Save();
			}
			VaultSealPathBox.Text = ActiveSeal.SourcePath;
			RefreshSignModeVisuals();
		}
		catch (Exception err) {
			VaultSealPathBox.Text = Settings.DefaultSealPath;
			MessageBox.Show($"载入印章失败：{err.Message}", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
		}
	}

	private void SelectPrivateKey_Click(object sender, RoutedEventArgs e) {
		var dlg = new OpenFileDialog {
			Title = "选择 ML-DSA-65 私钥文件",
			Filter = "PEM 密钥文件 (*.pem;*.key)|*.pem;*.key|所有文件 (*.*)|*.*"
		};
		if (dlg.ShowDialog() != true) {
			return;
		}
		try {
			using SigningKey key = MlDsa65.ImportPrivatePem(File.ReadAllText(dlg.FileName, Encoding.UTF8));
			Settings.DefaultPrivateKeyPath = dlg.FileName;
			string pub_pem = MlDsa65.ExportPublicPem(key.PublicKey);
			string kid = new TrustStore().Add(key.PublicKey);
			if (!Settings.TrustedKeys.Any(k => string.Equals(k.Kid, kid, StringComparison.OrdinalIgnoreCase))) {
				Settings.TrustedKeys.Add(new TrustedKeyEntry {
					Label = $"本机签发密钥 ({Path.GetFileName(dlg.FileName)})",
					Kid = kid,
					PublicPem = pub_pem,
					SourcePath = dlg.FileName
				});
			}
			Settings.Save();
			RefreshVaultUi();
		}
		catch (Exception err) {
			MessageBox.Show($"私钥无效：{err.Message}", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void GenerateKeyPair_Click(object sender, RoutedEventArgs e) {
		var dlg = new OpenFolderDialog {
			Title = "选择新 ML-DSA-65 密钥对的保存目录"
		};
		if (dlg.ShowDialog() != true) {
			return;
		}
		string dir = dlg.FolderName;
		string priv_path = Path.Combine(dir, "private_key.pem");
		string pub_path = Path.Combine(dir, "public_key.pem");
		if (File.Exists(priv_path) || File.Exists(pub_path)) {
			MessageBox.Show("该目录已存在 private_key.pem 或 public_key.pem，请换一个空目录以免覆盖旧密钥。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Warning);
			return;
		}

		using SigningKey key = MlDsa65.GenerateKey();
		string priv_pem = MlDsa65.ExportPrivatePem(key);
		string pub_pem = MlDsa65.ExportPublicPem(key.PublicKey);
		File.WriteAllText(priv_path, $"{priv_pem}\n", new UTF8Encoding(false));
		File.WriteAllText(pub_path, $"{pub_pem}\n", new UTF8Encoding(false));

		string kid = new TrustStore().Add(key.PublicKey);
		Settings.DefaultPrivateKeyPath = priv_path;
		Settings.TrustedKeys.Add(new TrustedKeyEntry {
			Label = $"新建密钥 ({DateTime.Now:yyyy-MM-dd})",
			Kid = kid,
			PublicPem = pub_pem,
			SourcePath = pub_path
		});
		Settings.Save();
		RefreshVaultUi();
		MessageBox.Show($"已生成 NIST FIPS 204 ML-DSA-65 密钥对！\n\n公钥指纹 kid：{kid}\n私钥：{priv_path}\n公钥：{pub_path}", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Information);
	}

	private void CopyOwnPublicKey_Click(object sender, RoutedEventArgs e) {
		if (string.IsNullOrWhiteSpace(Settings.DefaultPrivateKeyPath) || !File.Exists(Settings.DefaultPrivateKeyPath)) {
			MessageBox.Show("请先选择或生成私钥。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Information);
			return;
		}
		using SigningKey key = MlDsa65.ImportPrivatePem(File.ReadAllText(Settings.DefaultPrivateKeyPath, Encoding.UTF8));
		Clipboard.SetText(MlDsa65.ExportPublicPem(key.PublicKey));
		MessageBox.Show("已将对应的 ML-DSA-65 公钥 PEM 复制到剪贴板！", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Information);
	}

	private async void SelectDefaultSeal_Click(object sender, RoutedEventArgs e) {
		var dlg = new OpenFileDialog {
			Title = "选择默认印章文件（透明底 PNG 或矢量 SVG）",
			Filter = "印章图像 (*.svg;*.png)|*.svg;*.png"
		};
		if (dlg.ShowDialog() == true) {
			await LoadSealFromPathAsync(dlg.FileName, save_as_default: true);
		}
	}

	private void ImportTrustedKey_Click(object sender, RoutedEventArgs e) {
		var dlg = new OpenFileDialog {
			Title = "导入可信公钥 (.pem)",
			Filter = "PEM 公钥文件 (*.pem;*.pub)|*.pem;*.pub|所有文件 (*.*)|*.*"
		};
		if (dlg.ShowDialog() == true) {
			ImportTrustedPemFile(dlg.FileName);
		}
	}

	private void ImportTrustedPemFile(string pem_path) {
		try {
			string pem = File.ReadAllText(pem_path, Encoding.UTF8).Trim();
			string kid = new TrustStore().AddPem(pem);
			if (Settings.TrustedKeys.Any(k => string.Equals(k.Kid, kid, StringComparison.OrdinalIgnoreCase))) {
				MessageBox.Show($"该公钥（kid: {kid}）已在信任库中。", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Information);
				return;
			}
			Settings.TrustedKeys.Add(new TrustedKeyEntry {
				Label = Path.GetFileNameWithoutExtension(pem_path),
				Kid = kid,
				PublicPem = pem,
				SourcePath = pem_path
			});
			Settings.Save();
			RefreshVaultUi();
		}
		catch (Exception err) {
			MessageBox.Show($"公钥导入失败：{err.Message}", "SealMark Studio", MessageBoxButton.OK, MessageBoxImage.Error);
		}
	}

	private void RemoveTrustedKey_Click(object sender, RoutedEventArgs e) {
		if (TrustedKeysList.SelectedItem is TrustedKeyEntry selected) {
			Settings.TrustedKeys.Remove(selected);
			Settings.Save();
			RefreshVaultUi();
		}
	}
}
