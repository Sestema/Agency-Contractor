using System;
using System.IO;
using System.Threading;
using System.Threading.Tasks;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using OpenCvSharp;
using Win11DesktopApp.Services;
using Window = System.Windows.Window;
using Point = System.Windows.Point;
using Rect = System.Windows.Rect;
using Size = System.Windows.Size;

namespace Win11DesktopApp.Views
{
    public partial class ImageEditorWindow : Window
    {
        private readonly ImageEnhancementService _service = new();
        private readonly string _originalPath;
        private Mat _originalMat;
        private Mat _currentMat;

        private bool _isDragging;
        private bool _isPanning;
        private bool _isCropMode;
        private Point _dragStart;
        private Point _panMouseStart;
        private double _panStartX;
        private double _panStartY;
        private bool _hasCropSelection;
        private bool _isLoaded;
        private double _zoom = 1.0;
        private double _panX;
        private double _panY;
        private int _lastPixW;
        private int _lastPixH;
        private BitmapImage? _latestEditedBitmap;
        private BitmapImage? _originalPreviewBitmap;

        private readonly DispatcherTimer _debounceTimer = new() { Interval = TimeSpan.FromMilliseconds(120) };
        private const int PreviewMaxDim = 900;
        private Mat? _previewMat;
        private CancellationTokenSource? _renderCts;
        private bool _isRendering;

        public bool Saved { get; private set; }
        public string? ResultPath { get; private set; }
        public bool LoadFailed { get; private set; }

        private static string Res(string key, string fallback)
            => Application.Current?.TryFindResource(key) as string ?? fallback;

        public ImageEditorWindow(string imagePath)
        {
            InitializeComponent();
            _originalPath = imagePath;

            try
            {
                if (string.IsNullOrWhiteSpace(imagePath))
                    throw new FileNotFoundException(Res("MsgFileNotFound", "File not found."));

                if (!File.Exists(imagePath))
                    throw new FileNotFoundException(Res("MsgFileNotFound", "File not found."), imagePath);

                if (new FileInfo(imagePath).Length <= 0)
                    throw new IOException(Res("MsgOpenFileFail", "Could not open file."));

                _originalMat = LoadWithRetry(imagePath);
                _currentMat = _originalMat.Clone();
                BuildPreviewMat();
                BuildOriginalPreviewBitmap();
                UpdateImageMeta();
            }
            catch (Exception ex)
            {
                LoadFailed = true;
                LoggingService.LogWarning("ImageEditorWindow.Load", $"Failed to open '{imagePath}': {ex.Message}");
                _originalMat = new Mat(100, 100, MatType.CV_8UC3, new Scalar(255, 255, 255));
                _currentMat = _originalMat.Clone();
                Loaded += (_, _) =>
                {
                    var fmt = Res("MsgFileOpenError", "Could not open file:\n{0}");
                    var ttl = Res("TitleError", "Error");
                    AppMessageBox.Show(string.Format(fmt, ex.Message), ttl, MessageBoxButton.OK, MessageBoxImage.Error);
                    Close();
                };
                return;
            }

            _debounceTimer.Tick += DebounceTimer_Tick;

            Loaded += OnLoaded;
            SizeChanged += (_, _) => { if (_isLoaded) ScheduleRefresh(); };
        }

        private Mat LoadWithRetry(string path, int maxAttempts = 3)
        {
            for (int i = 1; i <= maxAttempts; i++)
            {
                try
                {
                    return _service.LoadImage(path);
                }
                catch (IOException) when (i < maxAttempts)
                {
                }
                catch (UnauthorizedAccessException) when (i < maxAttempts)
                {
                }
            }
            return _service.LoadImage(path);
        }

        private void BuildPreviewMat()
        {
            _previewMat?.Dispose();
            int maxDim = Math.Max(_currentMat.Cols, _currentMat.Rows);
            if (maxDim > PreviewMaxDim)
            {
                double s = (double)PreviewMaxDim / maxDim;
                _previewMat = new Mat();
                Cv2.Resize(_currentMat, _previewMat, new OpenCvSharp.Size(0, 0), s, s, InterpolationFlags.Area);
            }
            else
            {
                _previewMat = _currentMat.Clone();
            }
            UpdateImageMeta();
        }

        private void BuildOriginalPreviewBitmap()
        {
            try
            {
                int maxDim = Math.Max(_originalMat.Cols, _originalMat.Rows);
                using var preview = new Mat();
                if (maxDim > PreviewMaxDim)
                {
                    double s = (double)PreviewMaxDim / maxDim;
                    Cv2.Resize(_originalMat, preview, new OpenCvSharp.Size(0, 0), s, s, InterpolationFlags.Area);
                }
                else
                {
                    _originalMat.CopyTo(preview);
                }

                Cv2.ImEncode(".bmp", preview, out byte[] buf);
                using var ms = new MemoryStream(buf);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();
                _originalPreviewBitmap = bi;
            }
            catch
            {
                _originalPreviewBitmap = null;
            }
        }

        private void UpdateImageMeta()
        {
            if (ImageMetaText == null || _currentMat == null || _currentMat.Empty())
                return;
            var name = Path.GetFileName(_originalPath);
            ImageMetaText.Text = string.IsNullOrWhiteSpace(name)
                ? $"{_currentMat.Cols} × {_currentMat.Rows} px"
                : $"{name}  •  {_currentMat.Cols} × {_currentMat.Rows} px";
        }

        private void OnLoaded(object sender, RoutedEventArgs e)
        {
            _isLoaded = true;
            RefreshPreviewAsync();
        }

        private void ScheduleRefresh()
        {
            _debounceTimer.Stop();
            _debounceTimer.Start();
        }

        private void DebounceTimer_Tick(object? sender, EventArgs e)
        {
            _debounceTimer.Stop();
            RefreshPreviewAsync();
        }

        private async void RefreshPreviewAsync()
        {
            if (!_isLoaded || _previewMat == null || _previewMat.Empty()) return;
            if (_isRendering)
            {
                _renderCts?.Cancel();
                ScheduleRefresh();
                return;
            }

            _isRendering = true;
            _renderCts?.Dispose();
            _renderCts = new CancellationTokenSource();
            var token = _renderCts.Token;

            var sliders = ReadSliderValues();
            var srcMat = _previewMat;

            try
            {
                var (bitmap, pixW, pixH) = await Task.Run<(BitmapImage? bitmap, int pixW, int pixH)>(() =>
                {
                    if (token.IsCancellationRequested) return (null, 0, 0);

                    var result = ApplySliderChain(srcMat, sliders, token);
                    if (result == null)
                        return (null, 0, 0);

                    Cv2.ImEncode(".bmp", result, out byte[] buf);
                    int w = result.Cols, h = result.Rows;
                    result.Dispose();

                    var ms = new MemoryStream(buf);
                    var bi = new BitmapImage();
                    bi.BeginInit();
                    bi.CacheOption = BitmapCacheOption.OnLoad;
                    bi.StreamSource = ms;
                    bi.EndInit();
                    bi.Freeze();
                    ms.Dispose();

                    return (bi, w, h);
                }, token);

                if (token.IsCancellationRequested || bitmap == null) return;

                _latestEditedBitmap = bitmap;
                _lastPixW = pixW;
                _lastPixH = pixH;
                PreviewImage.Source = bitmap;
                PositionPreviewImage();
            }
            catch (OperationCanceledException) { }
            catch (Exception ex) { LoggingService.LogWarning("ImageEditor.RefreshPreview", ex.Message); }
            finally { _isRendering = false; }
        }

        private void PositionPreviewImage()
        {
            int pixW = _lastPixW > 0 ? _lastPixW : (PreviewImage.Source as BitmapSource)?.PixelWidth ?? 0;
            int pixH = _lastPixH > 0 ? _lastPixH : (PreviewImage.Source as BitmapSource)?.PixelHeight ?? 0;
            if (pixW <= 0 || pixH <= 0)
                return;

            double canvasW = ImageCanvas.ActualWidth > 0 ? ImageCanvas.ActualWidth : 600;
            double canvasH = ImageCanvas.ActualHeight > 0 ? ImageCanvas.ActualHeight : 400;
            double scale = Math.Min(canvasW / pixW, canvasH / pixH) * _zoom;
            double imgW = pixW * scale;
            double imgH = pixH * scale;

            double maxPanX = Math.Max(0, (imgW - canvasW) / 2);
            double maxPanY = Math.Max(0, (imgH - canvasH) / 2);
            _panX = Math.Clamp(_panX, -maxPanX, maxPanX);
            _panY = Math.Clamp(_panY, -maxPanY, maxPanY);

            Canvas.SetLeft(PreviewImage, (canvasW - imgW) / 2 + _panX);
            Canvas.SetTop(PreviewImage, (canvasH - imgH) / 2 + _panY);
            PreviewImage.Width = imgW;
            PreviewImage.Height = imgH;
            UpdateCanvasCursor();
        }

        private void UpdateCanvasCursor()
        {
            if (ImageCanvas == null)
                return;
            if (_isCropMode)
                ImageCanvas.Cursor = Cursors.Cross;
            else if (_zoom > 1.01)
                ImageCanvas.Cursor = Cursors.SizeAll;
            else
                ImageCanvas.Cursor = Cursors.Arrow;
        }

        private void SetCropMode(bool enabled)
        {
            _isCropMode = enabled;
            if (!enabled)
                ClearCropSelection();

            if (BtnCrop != null)
            {
                BtnCrop.Background = (Brush)FindResource(enabled ? "AccentBrush" : "WindowBackgroundBrush");
                BtnCrop.BorderBrush = (Brush)FindResource(enabled ? "AccentBrush" : "CardBorderBrush");
                BtnCrop.Foreground = enabled ? Brushes.White : (Brush)FindResource("ForegroundBrush");
            }
            UpdateCanvasCursor();
        }

        private readonly struct SliderValues
        {
            public int Brightness { get; init; }
            public int Contrast { get; init; }
            public int Saturation { get; init; }
            public int Warmth { get; init; }
            public int Denoise { get; init; }
            public int Sharpen { get; init; }
            public double Deskew { get; init; }
            public double Gamma { get; init; }
        }

        private SliderValues ReadSliderValues() => new()
        {
            Brightness = (int)BrightnessSlider.Value,
            Contrast = (int)ContrastSlider.Value,
            Saturation = (int)SaturationSlider.Value,
            Warmth = (int)WarmthSlider.Value,
            Denoise = (int)DenoiseSlider.Value,
            Sharpen = (int)SharpenSlider.Value,
            Deskew = DeskewSlider.Value,
            Gamma = GammaSlider.Value
        };

        private Mat ApplySlidersFull(Mat src)
        {
            return ApplySliderChain(src, ReadSliderValues())
                ?? src.Clone();
        }

        private Mat? ApplySliderChain(Mat src, SliderValues sliders, CancellationToken token = default)
        {
            Mat result = src;
            var needsDispose = false;

            void Replace(Mat next)
            {
                if (needsDispose)
                    result.Dispose();
                result = next;
                needsDispose = true;
            }

            if (token.IsCancellationRequested)
            {
                if (needsDispose)
                    result.Dispose();
                return null;
            }

            if (sliders.Brightness != 0 || sliders.Contrast != 0)
                Replace(_service.AdjustBrightnessContrast(result, sliders.Brightness, sliders.Contrast));

            if (sliders.Saturation != 0)
                Replace(_service.AdjustSaturation(result, sliders.Saturation));

            if (sliders.Warmth != 0)
                Replace(_service.AdjustWarmth(result, sliders.Warmth));

            if (Math.Abs(sliders.Gamma - 1.0) > 0.05)
                Replace(_service.GammaCorrection(result, sliders.Gamma));

            if (token.IsCancellationRequested)
            {
                if (needsDispose)
                    result.Dispose();
                return null;
            }

            if (sliders.Denoise > 0)
                Replace(_service.Denoise(result, sliders.Denoise));

            if (sliders.Sharpen > 0)
                Replace(_service.Sharpen(result, sliders.Sharpen / 50.0));

            if (token.IsCancellationRequested)
            {
                if (needsDispose)
                    result.Dispose();
                return null;
            }

            if (Math.Abs(sliders.Deskew) > 0.01)
                Replace(_service.Deskew(result, sliders.Deskew));

            if (!needsDispose)
                result = src.Clone();

            return result;
        }

        private void ShowMat(Mat mat)
        {
            try
            {
                Cv2.ImEncode(".bmp", mat, out byte[] buf);
                using var ms = new MemoryStream(buf);
                var bi = new BitmapImage();
                bi.BeginInit();
                bi.CacheOption = BitmapCacheOption.OnLoad;
                bi.StreamSource = ms;
                bi.EndInit();
                bi.Freeze();

                PreviewImage.Source = bi;

                double canvasW = ImageCanvas.ActualWidth > 0 ? ImageCanvas.ActualWidth : 600;
                double canvasH = ImageCanvas.ActualHeight > 0 ? ImageCanvas.ActualHeight : 400;

                double scaleX = canvasW / bi.PixelWidth;
                double scaleY = canvasH / bi.PixelHeight;
                double scale = Math.Min(scaleX, scaleY);

                double imgW = bi.PixelWidth * scale;
                double imgH = bi.PixelHeight * scale;
                double offsetX = (canvasW - imgW) / 2;
                double offsetY = (canvasH - imgH) / 2;

                Canvas.SetLeft(PreviewImage, offsetX);
                Canvas.SetTop(PreviewImage, offsetY);
                PreviewImage.Width = imgW;
                PreviewImage.Height = imgH;
            }
            catch (Exception ex) { LoggingService.LogWarning("ImageEditor.RefreshPreview", ex.Message); }
        }

        private void Slider_ValueChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
        {
            if (!_isLoaded) return;
            BrightnessValueText.Text = ((int)BrightnessSlider.Value).ToString();
            ContrastValueText.Text = ((int)ContrastSlider.Value).ToString();
            SaturationValueText.Text = ((int)SaturationSlider.Value).ToString();
            WarmthValueText.Text = ((int)WarmthSlider.Value).ToString();
            DeskewValueText.Text = $"{DeskewSlider.Value:F1}°";
            GammaValueText.Text = $"{GammaSlider.Value:F1}";
            DenoiseValueText.Text = ((int)DenoiseSlider.Value).ToString();
            SharpenValueText.Text = ((int)SharpenSlider.Value).ToString();
            ScheduleRefresh();
        }

        private void Slider_MouseDoubleClick(object sender, MouseButtonEventArgs e)
        {
            if (sender is not Slider slider)
                return;
            if (double.TryParse(slider.Tag?.ToString(), System.Globalization.NumberStyles.Float,
                    System.Globalization.CultureInfo.InvariantCulture, out var def))
            {
                slider.Value = def;
                e.Handled = true;
            }
        }

        private void Canvas_PreviewMouseWheel(object sender, MouseWheelEventArgs e)
        {
            double factor = e.Delta > 0 ? 1.18 : 1.0 / 1.18;
            SetZoom(_zoom * factor);
            e.Handled = true;
        }

        private void ZoomIn_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom * 1.25);

        private void ZoomOut_Click(object sender, RoutedEventArgs e) => SetZoom(_zoom / 1.25);

        private void ZoomReset_Click(object sender, RoutedEventArgs e) => SetZoom(1.0);

        private void SetZoom(double target)
        {
            _zoom = Math.Clamp(target, 1.0, 4.0);
            if (Math.Abs(_zoom - 1.0) < 0.03)
            {
                _zoom = 1.0;
                _panX = 0;
                _panY = 0;
            }
            ZoomResetBtn.Content = $"{Math.Round(_zoom * 100)}%";
            ClearCropSelection();
            PositionPreviewImage();
        }

        private void BtnCompare_MouseDown(object sender, MouseButtonEventArgs e)
        {
            if (_originalPreviewBitmap == null)
                return;
            PreviewImage.Source = _originalPreviewBitmap;
            PositionPreviewImage();
        }

        private void BtnCompare_MouseUp(object sender, MouseButtonEventArgs e) => RestoreEditedPreview();

        private void BtnCompare_MouseLeave(object sender, MouseEventArgs e) => RestoreEditedPreview();

        private void RestoreEditedPreview()
        {
            if (_latestEditedBitmap == null || ReferenceEquals(PreviewImage.Source, _latestEditedBitmap))
                return;
            PreviewImage.Source = _latestEditedBitmap;
            PositionPreviewImage();
        }

        // --- Crop selection ---
        private void Canvas_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
        {
            if (!_isCropMode)
            {
                if (_zoom <= 1.01)
                    return;
                _isPanning = true;
                _panMouseStart = e.GetPosition(ImageCanvas);
                _panStartX = _panX;
                _panStartY = _panY;
                ImageCanvas.CaptureMouse();
                return;
            }

            if (!TryGetDisplayedImageBounds(out var imageBounds))
                return;

            var mousePos = e.GetPosition(ImageCanvas);
            if (!imageBounds.Contains(mousePos))
                return;

            _isDragging = true;
            _dragStart = ClampPointToRect(mousePos, imageBounds);
            CropRect.Visibility = Visibility.Visible;
            Canvas.SetLeft(CropRect, _dragStart.X);
            Canvas.SetTop(CropRect, _dragStart.Y);
            CropRect.Width = 0;
            CropRect.Height = 0;
            _hasCropSelection = false;
            ImageCanvas.CaptureMouse();
        }

        private void Canvas_MouseMove(object sender, MouseEventArgs e)
        {
            if (_isPanning)
            {
                var pos = e.GetPosition(ImageCanvas);
                _panX = _panStartX + (pos.X - _panMouseStart.X);
                _panY = _panStartY + (pos.Y - _panMouseStart.Y);
                PositionPreviewImage();
                return;
            }

            if (!_isDragging) return;
            if (!TryGetDisplayedImageBounds(out var imageBounds))
                return;

            var mousePos = ClampPointToRect(e.GetPosition(ImageCanvas), imageBounds);
            double x = Math.Min(mousePos.X, _dragStart.X);
            double y = Math.Min(mousePos.Y, _dragStart.Y);
            double w = Math.Abs(mousePos.X - _dragStart.X);
            double h = Math.Abs(mousePos.Y - _dragStart.Y);

            Canvas.SetLeft(CropRect, x);
            Canvas.SetTop(CropRect, y);
            CropRect.Width = w;
            CropRect.Height = h;
        }

        private void Canvas_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
        {
            if (_isPanning)
            {
                _isPanning = false;
                ImageCanvas.ReleaseMouseCapture();
                return;
            }

            _isDragging = false;
            ImageCanvas.ReleaseMouseCapture();
            _hasCropSelection = CropRect.Width > 5 && CropRect.Height > 5;
            if (!_hasCropSelection)
                CropRect.Visibility = Visibility.Collapsed;
        }

        private void BtnCrop_Click(object sender, RoutedEventArgs e)
        {
            if (!_isCropMode)
            {
                SetCropMode(true);
                StatusText.Text = Application.Current.TryFindResource("ImgEditorDrawCrop") as string
                    ?? "Намалюйте область для обрізки на фото.";
                return;
            }

            if (!_hasCropSelection)
            {
                SetCropMode(false);
                StatusText.Text = string.Empty;
                return;
            }

            if (!TryGetDisplayedImageBounds(out var imageBounds))
                return;

            double imgLeft = imageBounds.Left;
            double imgTop = imageBounds.Top;
            double imgW = imageBounds.Width;
            double imgH = imageBounds.Height;

            var cropRect = new Rect(
                Canvas.GetLeft(CropRect),
                Canvas.GetTop(CropRect),
                CropRect.Width,
                CropRect.Height);
            cropRect.Intersect(imageBounds);

            if (cropRect.Width <= 1 || cropRect.Height <= 1)
            {
                ClearCropSelection();
                StatusText.Text = Application.Current.TryFindResource("ImgEditorDrawCrop") as string
                    ?? "Намалюйте область для обрізки на фото.";
                return;
            }

            double cropL = cropRect.Left;
            double cropT = cropRect.Top;
            double cropW = cropRect.Width;
            double cropH = cropRect.Height;

            var adjusted = ApplySlidersFull(_currentMat);
            int matW = adjusted.Cols;
            int matH = adjusted.Rows;

            double scaleX = matW / imgW;
            double scaleY = matH / imgH;

            int rx = (int)((cropL - imgLeft) * scaleX);
            int ry = (int)((cropT - imgTop) * scaleY);
            int rw = (int)(cropW * scaleX);
            int rh = (int)(cropH * scaleY);

            var cropped = _service.CropRegion(adjusted, rx, ry, rw, rh);
            adjusted.Dispose();

            _currentMat.Dispose();
            _currentMat = cropped;
            ResetSlidersQuiet();
            BuildPreviewMat();

            SetCropMode(false);
            SetZoom(1.0);
            RefreshPreviewAsync();
            StatusText.Text = Application.Current.TryFindResource("ImgEditorCropped") as string ?? "Обрізано!";
        }

        private void BtnRotateLeft_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty()) return;
                var rotated = _service.Rotate90(_currentMat, false);
                _currentMat.Dispose();
                _currentMat = rotated;
                BuildPreviewMat();
                ClearCropSelection();
                RefreshPreviewAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ImageEditorWindow.BtnRotateLeft", ex.Message);
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnRotateRight_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty()) return;
                var rotated = _service.Rotate90(_currentMat, true);
                _currentMat.Dispose();
                _currentMat = rotated;
                BuildPreviewMat();
                ClearCropSelection();
                RefreshPreviewAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ImageEditorWindow.BtnRotateRight", ex.Message);
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnFlipHorizontal_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty()) return;
                var flipped = _service.FlipHorizontal(_currentMat);
                _currentMat.Dispose();
                _currentMat = flipped;
                BuildPreviewMat();
                ClearCropSelection();
                RefreshPreviewAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ImageEditorWindow.BtnFlipHorizontal", ex.Message);
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnFlipVertical_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty()) return;
                var flipped = _service.FlipVertical(_currentMat);
                _currentMat.Dispose();
                _currentMat = flipped;
                BuildPreviewMat();
                ClearCropSelection();
                RefreshPreviewAsync();
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ImageEditorWindow.BtnFlipVertical", ex.Message);
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnAutoEnhance_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty()) return;
                var enhanced = _service.AutoEnhance(_currentMat);
                _currentMat.Dispose();
                _currentMat = enhanced;
                ResetSlidersQuiet();
                BuildPreviewMat();
                ClearCropSelection();
                RefreshPreviewAsync();
                StatusText.Text = Application.Current.TryFindResource("ImgEditorAutoEnhanceDone") as string ?? "Авто-покращення застосовано!";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnPerspective_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty()) return;
                var corrected = _service.PerspectiveCorrect(_currentMat);
                if (corrected == null)
                {
                    StatusText.Text = Application.Current.TryFindResource("ImgEditorPerspectiveNotFound") as string
                        ?? "Контур документа не знайдено. Спробуйте зробити фото з більшим контрастом.";
                    return;
                }
                _currentMat.Dispose();
                _currentMat = corrected;
                _isLoaded = false;
                DeskewSlider.Value = 0;
                _isLoaded = true;
                BuildPreviewMat();
                ClearCropSelection();
                RefreshPreviewAsync();
                StatusText.Text = Application.Current.TryFindResource("ImgEditorPerspectiveDone") as string ?? "Перспективу виправлено!";
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnReset_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_originalMat == null || _originalMat.Empty()) return;
                _currentMat?.Dispose();
                _currentMat = _originalMat.Clone();
                ResetSlidersQuiet();
                BuildPreviewMat();
                SetCropMode(false);
                SetZoom(1.0);
                RefreshPreviewAsync();
                StatusText.Text = Application.Current.TryFindResource("ImgEditorResetDone") as string ?? "Відновлено оригінал.";
            }
            catch (Exception ex)
            {
                LoggingService.LogError("ImageEditorWindow.BtnReset", ex.Message);
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void ResetSlidersQuiet()
        {
            _isLoaded = false;
            BrightnessSlider.Value = 0;
            ContrastSlider.Value = 0;
            SaturationSlider.Value = 0;
            WarmthSlider.Value = 0;
            DeskewSlider.Value = 0;
            GammaSlider.Value = 1.0;
            DenoiseSlider.Value = 0;
            SharpenSlider.Value = 0;
            _isLoaded = true;
            BrightnessValueText.Text = "0";
            ContrastValueText.Text = "0";
            SaturationValueText.Text = "0";
            WarmthValueText.Text = "0";
            DeskewValueText.Text = "0.0°";
            GammaValueText.Text = "1.0";
            DenoiseValueText.Text = "0";
            SharpenValueText.Text = "0";
        }

        private void BtnSave_Click(object sender, RoutedEventArgs e)
        {
            try
            {
                if (_currentMat == null || _currentMat.Empty())
                {
                    StatusText.Text = Res("MsgOpenFileFail", "Could not open file.");
                    return;
                }

                var final = ApplySlidersFull(_currentMat);
                var outPath = Path.Combine(Path.GetTempPath(), $"edited_{Guid.NewGuid():N}{Path.GetExtension(_originalPath)}");
                _service.SaveImage(final, outPath);
                final.Dispose();

                ResultPath = outPath;
                Saved = true;
                DialogResult = true;
                Close();
            }
            catch (Exception ex)
            {
                StatusText.Text = $"Error: {ex.Message}";
            }
        }

        private void BtnCancel_Click(object sender, RoutedEventArgs e)
        {
            Saved = false;
            DialogResult = false;
            Close();
        }

        protected override void OnClosed(EventArgs e)
        {
            _debounceTimer?.Stop();
            _renderCts?.Cancel();
            _renderCts?.Dispose();
            _previewMat?.Dispose();
            _currentMat?.Dispose();
            _originalMat?.Dispose();
            base.OnClosed(e);
        }

        private void ClearCropSelection()
        {
            CropRect.Visibility = Visibility.Collapsed;
            CropRect.Width = 0;
            CropRect.Height = 0;
            _hasCropSelection = false;
        }

        private bool TryGetDisplayedImageBounds(out Rect bounds)
        {
            double left = Canvas.GetLeft(PreviewImage);
            double top = Canvas.GetTop(PreviewImage);

            if (double.IsNaN(left) || double.IsNaN(top) || PreviewImage.Width <= 0 || PreviewImage.Height <= 0)
            {
                bounds = Rect.Empty;
                return false;
            }

            bounds = new Rect(left, top, PreviewImage.Width, PreviewImage.Height);
            return true;
        }

        private static Point ClampPointToRect(Point point, Rect rect)
        {
            return new Point(
                Math.Max(rect.Left, Math.Min(point.X, rect.Right)),
                Math.Max(rect.Top, Math.Min(point.Y, rect.Bottom)));
        }
    }
}
