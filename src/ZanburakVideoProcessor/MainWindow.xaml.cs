using System.Collections.Concurrent;
using System.Diagnostics;
using System.Globalization;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Animation;
using System.Windows.Media.Effects;
using System.Windows.Media.Imaging;
using Ellipse = System.Windows.Shapes.Ellipse;
using System.Windows.Threading;
using ZanburakVideoProcessor.Models;
using ZanburakVideoProcessor.Services;

namespace ZanburakVideoProcessor;

public partial class MainWindow : Window
{
    private readonly string? _taskId;
    private readonly string? _apiHint;
    private readonly FfmpegLocator _ffmpeg = new();
    private FfmpegEncoder? _encoder;
    private CancellationTokenSource? _cts;
    private TaskPayload? _task;
    private bool _busy;
    private readonly Stopwatch _stopwatch = new();
    private readonly DispatcherTimer _uiTimer = new();
    private readonly DispatcherTimer _playerTimer = new();
    private readonly DispatcherTimer _spinnerTimer = new();
    private Border? _currentActiveLogPill;
    private TextBlock? _currentActiveLogText;
    private int _videoDurationSeconds = 0;
    private long _totalInputSizeBytes = 0;
    private string? _currentVideoPath;
    private string? _rawVideoPath;
    private enum VideoPlaybackMode { Raw, Processed }
    private VideoPlaybackMode _activeVideoMode = VideoPlaybackMode.Raw;
    private Dictionary<int, string> _renderedVideos = new();
    private int _currentRenderedQuality = 0;
    private bool _isPlaying;
    private bool _isUserSeeking;
    private DateTime _lastSeekTime = DateTime.MinValue;
    private double _lastScrubberFraction = 0;
    private bool _isFullscreen;
    private WindowState _prevWindowState;
    private WindowStyle _prevWindowStyle;
    private double _previousVolume = 1.0;
    private bool _isCompleted;

    // Track step statuses so language/theme toggle refreshes them accurately
    private StepState _step1State = StepState.Pending;
    private double _step1Pct = 0;
    private StepState _step2State = StepState.Pending;
    private double _step2Pct = 0;
    private StepState _step3State = StepState.Pending;
    private double _step3Pct = 0;

    // Watermark cached path
    private string? _cachedWatermarkImagePath;

    // Horizontal drag-to-scroll fields
    private bool _isDraggingScroll;
    private Point _scrollStartPoint;
    private double _scrollStartOffset;

    // Dynamic scrubber frame preview cache and background generator
    private readonly ConcurrentDictionary<int, BitmapSource> _scrubberFrameCache = new();
    private string? _thumbsTempDir;
    private CancellationTokenSource? _thumbGenCts;
    private CancellationTokenSource? _onDemandThumbCts;
    private int _thumbIntervalSeconds = 1;
    private int _lastRequestedSecond = -1;

    // Theme & Language
    private bool _isDark;
    private bool _isPersian;

    // Player controls auto-hide & playback speed
    private readonly DispatcherTimer _controlsHideTimer = new();
    private double _currentSpeedRatio = 1.0;

    public MainWindow(string? taskId, string? apiHint = null)
    {
        InitializeComponent();
        _taskId = taskId;
        _apiHint = apiHint;

        _isPersian = true;
        ApplyLanguage();

        _uiTimer.Interval = TimeSpan.FromSeconds(1);
        _uiTimer.Tick += OnTimerTick;

        _playerTimer.Interval = TimeSpan.FromMilliseconds(100);
        _playerTimer.Tick += OnPlayerTimerTick;

        _spinnerTimer.Interval = TimeSpan.FromMilliseconds(100);
        _spinnerTimer.Tick += OnSpinnerTimerTick;
        _spinnerTimer.Start();

        _controlsHideTimer.Interval = TimeSpan.FromSeconds(2.5);
        _controlsHideTimer.Tick += OnControlsHideTimerTick;

        Loaded += async (_, _) => await InitializeAppAsync();
    }

    private async Task InitializeAppAsync()
    {
        LoadEmptyState();

        try
        {
            _ffmpeg.EnsureReady();
            _encoder = new FfmpegEncoder(_ffmpeg);
        }
        catch (Exception ex)
        {
            SetStatusBadge(_isPersian ? "خطا در FFmpeg" : "FFmpeg Error", false, "#991B1B", "#FEE2E2", "#DC2626");
            AddActivityLog($"FFmpeg initialization failed: {ex.Message}", LogType.Error);
            return;
        }

        // Start clean and ready for task or manual video selection!
        if (!string.IsNullOrWhiteSpace(_taskId))
        {
            await StartTaskPipelineAsync();
        }
    }

    private void LoadEmptyState()
    {
        // Top Header Status: System Idle
        var statusFg = _isDark ? "#CBD5E1" : "#475569";
        var statusBg = _isDark ? "#1E293B" : "#F1F5F9";
        var statusDot = _isDark ? "#64748B" : "#94A3B8";
        SetStatusBadge(_isPersian ? "سیستم آماده • در انتظار تسک" : "System Idle • Waiting for Task", true, statusFg, statusBg, statusDot);

        // Video Player & Controls: Empty
        VideoTimeText.Text = _isPersian ? "۰۰:۰۰ / ۰۰:۰۰" : "00:00 / 00:00";
        _lastScrubberFraction = 0;
        VideoPercentText.Text = FormatPercent(0);
        _videoDurationSeconds = 0;
        UpdateScrubberVisuals(0);
        ScrubberPreviewTooltip.Visibility = Visibility.Collapsed;
        _scrubberFrameCache.Clear();

        // Video Box: Show camera placeholder, hide image
        VideoPlaceholder.Visibility = Visibility.Visible;
        VideoPreviewImage.Visibility = Visibility.Collapsed;
        PlaceholderTitleText.Text = _isPersian ? "هیچ ویدیویی انتخاب نشده است" : "No Video Loaded";
        PlaceholderSubText.Text = _isPersian
            ? "برای انتخاب فایل ویدیو کلیک کنید یا در انتظار دریافت تسک از سرور بمانید"
            : "Click here to choose a video file or wait for task assignment";

        // Video Title & Meta
        VideoFileNameText.Text = _isPersian ? "فایلی بارگذاری نشده است" : "No file loaded";
        VideoMetaText.Text = _isPersian ? "-- • -- فریم/ثانیه • -- مگابایت • --" : "-- • -- fps • -- MB • --";

        // 5 Stats: All blank/placeholder
        StatUploadSpeed.Text = "--";
        StatFps.Text = "--";
        StatElapsed.Text = _isPersian ? "۰۰:۰۰" : "00:00";
        StatRemaining.Text = "--:--";
        StatOutputSize.Text = "--";

        // Processed Output Preview Card
        LockStatusLabel.Text = _isPersian ? "در انتظار شروع عملیات" : "Waiting for pipeline";
        UpdateThumbProgressArc(0);
        PreviewThumbPlaceholder.Visibility = Visibility.Visible;
        PreviewThumbImage.Visibility = Visibility.Collapsed;

        // Pipeline Stages: All 3 stages are Pending (simple outline circle)
        SetStepStatus(1, StepState.Pending, 0);
        SetStepStatus(2, StepState.Pending, 0);
        SetStepStatus(3, StepState.Pending, 0);

        // Applied Configuration: Blank / Disabled
        ConfigWatermarkText.Text = _isPersian ? "غیرفعال" : "Disabled";
        WatermarkLiveBadge.Visibility = Visibility.Collapsed;
        ConfigQualityText.Text = "--";
        ConfigDownloadText.Text = "--";
        PillDownload.Visibility = Visibility.Collapsed;
        ConfigFormatText.Text = "--";
        ConfigCodecText.Text = "--";
        ConfigDestPath.Text = "--";

        // Live Activity Log
        ActivityLogContainer.Children.Clear();
        AddActivityLog(
            _isPersian ? "سیستم راه‌اندازی شد و در حالت آماده‌باش قرار دارد." : "System initialized and waiting for tasks.",
            LogType.Info);
    }

    // ==================== PIPELINE DYNAMIC STEP ICONS ====================

    private enum StepState
    {
        Pending,
        Running,
        Completed
    }

    private void SetStepStatus(int stepNum, StepState state, double percent)
    {
        var pctRounded = (int)Math.Round(percent);
        var converter = new BrushConverter();
        var runningColor = (Brush)converter.ConvertFromString(_isDark ? "#60A5FA" : "#2563EB")!;
        var completedColor = (Brush)converter.ConvertFromString("#10B981")!;
        var pendingColor = (Brush)converter.ConvertFromString("#94A3B8")!;

        switch (stepNum)
        {
            case 1:
                _step1State = state;
                _step1Pct = percent;
                Step1PendingIcon.Visibility = state == StepState.Pending ? Visibility.Visible : Visibility.Collapsed;
                Step1SpinningIcon.Visibility = state == StepState.Running ? Visibility.Visible : Visibility.Collapsed;
                Step1CompletedIcon.Visibility = state == StepState.Completed ? Visibility.Visible : Visibility.Collapsed;
                Step1Bar.Value = percent;
                if (state == StepState.Completed)
                {
                    Step1Percent.Text = _isPersian ? $"• {ToPersianDigits("100")}٪ تکمیل شده" : "• 100% Completed";
                    Step1Percent.Foreground = completedColor;
                    Step1Bar.Foreground = completedColor;
                }
                else if (state == StepState.Running)
                {
                    Step1Percent.Text = _isPersian ? $"• {ToPersianDigits(pctRounded.ToString())}٪ در حال آپلود" : $"• {pctRounded}% Busy";
                    Step1Percent.Foreground = runningColor;
                    Step1Bar.Foreground = runningColor;
                }
                else
                {
                    Step1Percent.Text = _isPersian ? "در انتظار" : "Pending";
                    Step1Percent.Foreground = pendingColor;
                }
                break;

            case 2:
                _step2State = state;
                _step2Pct = percent;
                Step2PendingIcon.Visibility = state == StepState.Pending ? Visibility.Visible : Visibility.Collapsed;
                Step2SpinningIcon.Visibility = state == StepState.Running ? Visibility.Visible : Visibility.Collapsed;
                Step2CompletedIcon.Visibility = state == StepState.Completed ? Visibility.Visible : Visibility.Collapsed;
                Step2Bar.Value = percent;
                if (state == StepState.Completed)
                {
                    Step2Percent.Text = _isPersian ? $"• {ToPersianDigits("100")}٪ تکمیل شده" : "• 100% Completed";
                    Step2Percent.Foreground = completedColor;
                    Step2Bar.Foreground = completedColor;
                }
                else if (state == StepState.Running)
                {
                    Step2Percent.Text = _isPersian ? $"• {ToPersianDigits(pctRounded.ToString())}٪ در حال پردازش" : $"• {pctRounded}% Busy";
                    Step2Percent.Foreground = runningColor;
                    Step2Bar.Foreground = runningColor;
                }
                else
                {
                    Step2Percent.Text = _isPersian ? "در انتظار" : "Pending";
                    Step2Percent.Foreground = pendingColor;
                }
                break;

            case 3:
                _step3State = state;
                _step3Pct = percent;
                Step3PendingIcon.Visibility = state == StepState.Pending ? Visibility.Visible : Visibility.Collapsed;
                Step3SpinningIcon.Visibility = state == StepState.Running ? Visibility.Visible : Visibility.Collapsed;
                Step3CompletedIcon.Visibility = state == StepState.Completed ? Visibility.Visible : Visibility.Collapsed;
                Step3Bar.Value = percent;
                if (state == StepState.Completed)
                {
                    Step3Percent.Text = _isPersian ? $"• {ToPersianDigits("100")}٪ تکمیل شده" : "• 100% Completed";
                    Step3Percent.Foreground = completedColor;
                    Step3Bar.Foreground = completedColor;
                }
                else if (state == StepState.Running)
                {
                    Step3Percent.Text = _isPersian ? $"• {ToPersianDigits(pctRounded.ToString())}٪ در حال ارسال" : $"• {pctRounded}% Busy";
                    Step3Percent.Foreground = runningColor;
                    Step3Bar.Foreground = runningColor;
                }
                else
                {
                    Step3Percent.Text = _isPersian ? "در انتظار سرور" : "Server Upload";
                    Step3Percent.Foreground = pendingColor;
                }
                break;
        }
    }

    private void OnSpinnerTimerTick(object? sender, EventArgs e)
    {
        // Smooth rotation of the 8-dot circular spinner (advances 1 dot every 100ms)
        if (Step1SpinningIcon.Visibility == Visibility.Visible)
        {
            Step1SpinnerRotate.Angle = (Step1SpinnerRotate.Angle + 45) % 360;
        }
        if (Step2SpinningIcon.Visibility == Visibility.Visible)
        {
            Step2SpinnerRotate.Angle = (Step2SpinnerRotate.Angle + 45) % 360;
        }
        if (Step3SpinningIcon.Visibility == Visibility.Visible)
        {
            Step3SpinnerRotate.Angle = (Step3SpinnerRotate.Angle + 45) % 360;
        }
        if (ModalLoadingCard?.Visibility == Visibility.Visible)
        {
            ModalSpinnerRotate.Angle = (ModalSpinnerRotate.Angle + 20) % 360;
        }
    }

    private void OnVideoPlayerGridSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.NewSize.Width > 0 && e.NewSize.Height > 0)
        {
            VideoPlayerGrid.Clip = new RectangleGeometry(new Rect(0, 0, e.NewSize.Width, e.NewSize.Height), 14, 14);
        }
    }

    // ==================== HORIZONTAL DRAG SCROLL (DESTINATION PATH & OVERFLOW TEXTS) ====================
    private void OnDragScrollMouseDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            _isDraggingScroll = true;
            _scrollStartPoint = e.GetPosition(sv);
            _scrollStartOffset = sv.HorizontalOffset;
            sv.CaptureMouse();
            e.Handled = true;
        }
    }

    private void OnDragScrollMouseMove(object sender, MouseEventArgs e)
    {
        if (_isDraggingScroll && sender is ScrollViewer sv && e.LeftButton == MouseButtonState.Pressed)
        {
            var currentPoint = e.GetPosition(sv);
            var delta = currentPoint.X - _scrollStartPoint.X;
            sv.ScrollToHorizontalOffset(_scrollStartOffset - delta);
            e.Handled = true;
        }
    }

    private void OnDragScrollMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isDraggingScroll && sender is ScrollViewer sv)
        {
            _isDraggingScroll = false;
            sv.ReleaseMouseCapture();
            e.Handled = true;
        }
    }

    private void OnDragScrollWheel(object sender, MouseWheelEventArgs e)
    {
        if (sender is ScrollViewer sv)
        {
            sv.ScrollToHorizontalOffset(sv.HorizontalOffset - e.Delta);
            e.Handled = true;
        }
    }

    // ==================== VIDEO PLAYER & INSTANT SCRUBBER SEEKING ====================

    private void OnVideoContainerClicked(object sender, MouseButtonEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentVideoPath) || !File.Exists(_currentVideoPath))
        {
            OnPickSourceFile(sender, e);
            return;
        }
        OnTogglePlayPause(sender, e);
    }

    private void OnControlsBarClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
    }

    private void OnVideoPlayerMouseMove(object sender, MouseEventArgs e)
    {
        ShowPlayerControls();
    }

    private void OnVideoPlayerMouseLeave(object sender, MouseEventArgs e)
    {
        if (_isPlaying && !IsAnyPlayerMenuOpen())
        {
            HidePlayerControls();
        }
    }

    private void OnControlsHideTimerTick(object? sender, EventArgs e)
    {
        if (_isPlaying && !IsAnyPlayerMenuOpen() && !VideoPlayerGrid.IsMouseOver)
        {
            HidePlayerControls();
        }
    }

    private bool IsAnyPlayerMenuOpen()
    {
        return (QualityPopup != null && QualityPopup.IsOpen) ||
               (SpeedPopup != null && SpeedPopup.IsOpen) ||
               (VolumePopup != null && VolumePopup.IsOpen);
    }

    private void ShowPlayerControls()
    {
        if (PlayerControlsBar != null && PlayerControlsBar.Visibility != Visibility.Visible)
        {
            PlayerControlsBar.Visibility = Visibility.Visible;
        }
        _controlsHideTimer.Stop();
        if (_isPlaying)
        {
            _controlsHideTimer.Start();
        }
    }

    private void HidePlayerControls()
    {
        _controlsHideTimer.Stop();
        if (PlayerControlsBar != null)
        {
            PlayerControlsBar.Visibility = Visibility.Collapsed;
        }
    }

    private void OnTogglePlayPause(object sender, RoutedEventArgs e)
    {
        if (string.IsNullOrWhiteSpace(_currentVideoPath) || !File.Exists(_currentVideoPath))
        {
            OnPickSourceFile(sender, e);
            return;
        }

        if (_isPlaying)
        {
            PlayerMediaElement.Pause();
            _isPlaying = false;
            _playerTimer.Stop();
            PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 10 6 L 0 12 Z");
            ShowPlayerControls();
        }
        else
        {
            if (PlayerMediaElement.Source == null || PlayerMediaElement.Source.LocalPath != _currentVideoPath)
            {
                PlayerMediaElement.Source = new Uri(_currentVideoPath, UriKind.Absolute);
            }

            VideoPreviewImage.Visibility = Visibility.Collapsed;
            PlayerMediaElement.Play();
            _isPlaying = true;
            _playerTimer.Start();
            PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 3 0 L 3 12 L 0 12 Z M 6 0 L 9 0 L 9 12 L 6 12 Z");
            ShowPlayerControls();
        }
    }

    private void OnPlayerTimerTick(object? sender, EventArgs e)
    {
        if (!_isPlaying || _isUserSeeking) return;
        if ((DateTime.UtcNow - _lastSeekTime).TotalMilliseconds < 800) return;

        double currentSeconds = PlayerMediaElement.Position.TotalSeconds;
        double totalSeconds = _videoDurationSeconds > 0 ? _videoDurationSeconds : 0;

        if (PlayerMediaElement.NaturalDuration.HasTimeSpan && PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds > 0)
        {
            totalSeconds = PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds;
        }

        if (totalSeconds > 0)
        {
            var fraction = Math.Clamp(currentSeconds / totalSeconds, 0.0, 1.0);
            _lastScrubberFraction = fraction;
            UpdateScrubberVisuals(fraction);
            VideoPercentText.Text = FormatPercent((int)Math.Round(fraction * 100));
            VideoTimeText.Text = _isPersian
                ? $"{ToPersianDigits(FormatDuration((int)currentSeconds))} / {ToPersianDigits(FormatDuration((int)totalSeconds))}"
                : $"{FormatDuration((int)currentSeconds)} / {FormatDuration((int)totalSeconds)}";
        }
    }

    // Scrubber click & drag handlers (smooth dragging with floating preview thumbnail and single seek on release)
    private void OnScrubberMouseDown(object sender, MouseButtonEventArgs e)
    {
        _isUserSeeking = true;
        _lastSeekTime = DateTime.UtcNow;
        ScrubberContainer.CaptureMouse();
        UpdateScrubberDragPosition(e.GetPosition(ScrubberContainer).X);
        e.Handled = true;
    }

    private void OnScrubberMouseMove(object sender, MouseEventArgs e)
    {
        var mouseX = e.GetPosition(ScrubberContainer).X;
        if (_isUserSeeking && e.LeftButton == MouseButtonState.Pressed)
        {
            _lastSeekTime = DateTime.UtcNow;
            UpdateScrubberDragPosition(mouseX);
            e.Handled = true;
        }
        else if (ScrubberContainer.ActualWidth > 0 && _videoDurationSeconds > 0)
        {
            ShowScrubberTooltip(mouseX);
        }
    }

    private void OnScrubberMouseLeave(object sender, MouseEventArgs e)
    {
        // When mouse leaves the scrubber and user is not actively dragging, immediately close thumbnail
        if (!_isUserSeeking)
        {
            ScrubberPreviewTooltip.Visibility = Visibility.Collapsed;
        }
    }

    private void OnScrubberMouseUp(object sender, MouseButtonEventArgs e)
    {
        if (_isUserSeeking)
        {
            var mouseX = e.GetPosition(ScrubberContainer).X;
            var trackWidth = ScrubberContainer.ActualWidth;
            if (trackWidth > 0)
            {
                var fraction = Math.Clamp(mouseX / trackWidth, 0.0, 1.0);
                CommitSeek(fraction);
            }
            _lastSeekTime = DateTime.UtcNow;
            _isUserSeeking = false;
            ScrubberContainer.ReleaseMouseCapture();
            ScrubberPreviewTooltip.Visibility = Visibility.Collapsed;
            e.Handled = true;
        }
    }

    private void OnScrubberLostMouseCapture(object sender, MouseEventArgs e)
    {
        _isUserSeeking = false;
        ScrubberPreviewTooltip.Visibility = Visibility.Collapsed;
    }

    private void UpdateScrubberDragPosition(double mouseX)
    {
        var trackWidth = ScrubberContainer.ActualWidth;
        if (trackWidth <= 0) return;

        var fraction = Math.Clamp(mouseX / trackWidth, 0.0, 1.0);
        _lastScrubberFraction = fraction;
        UpdateScrubberVisuals(fraction);

        double totalSeconds = _videoDurationSeconds > 0 ? _videoDurationSeconds : 0;
        if (PlayerMediaElement.NaturalDuration.HasTimeSpan && PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds > 0)
        {
            totalSeconds = PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds;
        }

        var targetSeconds = fraction * totalSeconds;
        VideoPercentText.Text = FormatPercent((int)Math.Round(fraction * 100));
        VideoTimeText.Text = _isPersian
            ? $"{ToPersianDigits(FormatDuration((int)targetSeconds))} / {ToPersianDigits(FormatDuration((int)totalSeconds))}"
            : $"{FormatDuration((int)targetSeconds)} / {FormatDuration((int)totalSeconds)}";

        ShowScrubberTooltip(mouseX, targetSeconds);
    }

    private void ShowScrubberTooltip(double mouseX, double? explicitSeconds = null)
    {
        var trackWidth = ScrubberContainer.ActualWidth;
        if (trackWidth <= 0) return;

        double totalSeconds = _videoDurationSeconds > 0 ? _videoDurationSeconds : 0;
        if (PlayerMediaElement.NaturalDuration.HasTimeSpan && PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds > 0)
        {
            totalSeconds = PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds;
        }
        if (totalSeconds <= 0) return;

        var fraction = Math.Clamp(mouseX / trackWidth, 0.0, 1.0);
        var targetSeconds = explicitSeconds ?? (fraction * totalSeconds);
        int sec = (int)Math.Round(targetSeconds);

        ScrubberPreviewTime.Text = _isPersian
            ? ToPersianDigits(FormatDuration(sec))
            : FormatDuration(sec);

        // Position tooltip centered cleanly above the cursor relative to VideoPlayerGrid (outside the control bar)
        try
        {
            Point mouseInGrid = ScrubberContainer.TranslatePoint(new Point(mouseX, 0), VideoPlayerGrid);
            double cardWidth = ScrubberPreviewTooltip.ActualWidth > 0 ? ScrubberPreviewTooltip.ActualWidth : 98.0;
            double tipLeft = mouseInGrid.X - (cardWidth / 2.0);
            double maxLeft = Math.Max(10, VideoPlayerGrid.ActualWidth - cardWidth - 10);
            tipLeft = Math.Clamp(tipLeft, 10, maxLeft);
            ScrubberPreviewTooltip.Margin = new Thickness(tipLeft, 0, 0, 62);
        }
        catch
        {
            ScrubberPreviewTooltip.Margin = new Thickness(Math.Max(10, mouseX), 0, 0, 62);
        }

        UpdateScrubberPreviewImage(sec);
        ScrubberPreviewTooltip.Visibility = Visibility.Visible;
    }

    private void UpdateScrubberPreviewImage(int sec)
    {
        // 1. Direct cache hit
        if (_scrubberFrameCache.TryGetValue(sec, out var exactBmp))
        {
            ScrubberPreviewThumb.Source = exactBmp;
            return;
        }

        // 2. Nearest frame hit
        int closestSec = -1;
        int minDiff = int.MaxValue;
        foreach (var key in _scrubberFrameCache.Keys)
        {
            int diff = Math.Abs(key - sec);
            if (diff < minDiff)
            {
                minDiff = diff;
                closestSec = key;
            }
        }

        if (closestSec >= 0 && minDiff <= Math.Max(6, _thumbIntervalSeconds * 3))
        {
            if (_scrubberFrameCache.TryGetValue(closestSec, out var nearbyBmp))
            {
                ScrubberPreviewThumb.Source = nearbyBmp;
            }
        }
        else if (VideoPreviewImage.Source != null && ScrubberPreviewThumb.Source == null)
        {
            ScrubberPreviewThumb.Source = VideoPreviewImage.Source;
        }

        // 3. Request on-demand extraction for this exact second
        RequestOnDemandThumbnail(sec);
    }

    private void RequestOnDemandThumbnail(int sec)
    {
        if (string.IsNullOrEmpty(_currentVideoPath) || !File.Exists(_currentVideoPath) || _encoder == null) return;
        if (_scrubberFrameCache.ContainsKey(sec)) return;
        if (_lastRequestedSecond == sec) return;
        _lastRequestedSecond = sec;

        _onDemandThumbCts?.Cancel();
        _onDemandThumbCts?.Dispose();
        _onDemandThumbCts = new CancellationTokenSource();
        var token = _onDemandThumbCts.Token;

        var videoPath = _currentVideoPath;
        var thumbsDir = _thumbsTempDir ?? Path.GetTempPath();

        Task.Run(async () =>
        {
            try
            {
                await Task.Delay(35, token);
                if (token.IsCancellationRequested) return;

                var thumbFile = Path.Combine(thumbsDir, $"ondemand_{sec}.jpg");
                if (!File.Exists(thumbFile))
                {
                    await _encoder.ExtractThumbnailAsync(videoPath, thumbFile, sec, 160, 90, token);
                }

                if (File.Exists(thumbFile) && !token.IsCancellationRequested)
                {
                    var bmp = LoadFrozenBitmap(thumbFile);
                    if (bmp != null)
                    {
                        _scrubberFrameCache[sec] = bmp;

                        await Dispatcher.InvokeAsync(() =>
                        {
                            if (ScrubberPreviewTooltip.Visibility == Visibility.Visible && _lastRequestedSecond == sec)
                            {
                                ScrubberPreviewThumb.Source = bmp;
                            }
                        });
                    }
                }
            }
            catch { }
        }, token);
    }

    private static BitmapSource? LoadFrozenBitmap(string filePath)
    {
        try
        {
            var bytes = File.ReadAllBytes(filePath);
            using var ms = new MemoryStream(bytes);
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.StreamSource = ms;
            bitmap.EndInit();
            bitmap.Freeze();
            return bitmap;
        }
        catch
        {
            return null;
        }
    }

    private void CommitSeek(double fraction)
    {
        double totalSeconds = _videoDurationSeconds > 0 ? _videoDurationSeconds : 0;
        if (PlayerMediaElement.NaturalDuration.HasTimeSpan && PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds > 0)
        {
            totalSeconds = PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds;
        }

        var targetSeconds = fraction * totalSeconds;
        if (totalSeconds > 0)
        {
            PlayerMediaElement.Position = TimeSpan.FromSeconds(targetSeconds);

            if (!_isPlaying)
            {
                PlayerMediaElement.Play();
                PlayerMediaElement.Pause();
                VideoPreviewImage.Visibility = Visibility.Collapsed;
            }

            VideoPercentText.Text = FormatPercent((int)Math.Round(fraction * 100));
            VideoTimeText.Text = _isPersian
                ? $"{ToPersianDigits(FormatDuration((int)targetSeconds))} / {ToPersianDigits(FormatDuration((int)totalSeconds))}"
                : $"{FormatDuration((int)targetSeconds)} / {FormatDuration((int)totalSeconds)}";
        }
    }

    private void UpdateScrubberVisuals(double fraction)
    {
        var width = ScrubberContainer.ActualWidth;
        if (width <= 0) width = 360; // fallback default
        var fillWidth = Math.Clamp(fraction * width, 0, width);
        ScrubberFill.Width = fillWidth;
        var thumbMargin = Math.Clamp(fillWidth - 6, 0, Math.Max(0, width - 12));
        ScrubberThumb.Margin = new Thickness(thumbMargin, 0, 0, 0);
    }

    // ==================== VERTICAL VOLUME POPUP & CONTROLS ====================

    private void OnVolumeMouseEnter(object sender, MouseEventArgs e)
    {
        VolumePopup.IsOpen = true;
    }

    private void OnVolumeMouseLeave(object sender, MouseEventArgs e)
    {
        VolumePopup.IsOpen = false;
    }

    private void OnVolumeContainerMouseLeave(object sender, MouseEventArgs e)
    {
        VolumePopup.IsOpen = false;
    }

    private void OnVolumeMouseWheel(object sender, MouseWheelEventArgs e)
    {
        var delta = e.Delta > 0 ? 0.05 : -0.05;
        var newVol = Math.Clamp(VerticalVolumeSlider.Value + delta, 0, 1);
        VerticalVolumeSlider.Value = newVol;
        e.Handled = true;
    }

    private void OnVerticalVolumeChanged(object sender, RoutedPropertyChangedEventArgs<double> e)
    {
        PlayerMediaElement.Volume = e.NewValue;
        PlayerMediaElement.IsMuted = e.NewValue <= 0.001;

        if (VolumeLevelText != null)
        {
            VolumeLevelText.Text = FormatPercent((int)Math.Round(e.NewValue * 100));
        }

        UpdateVolumeIcon(e.NewValue);
    }

    private void OnToggleMute(object sender, RoutedEventArgs e)
    {
        if (PlayerMediaElement.IsMuted || VerticalVolumeSlider.Value <= 0.001)
        {
            var restore = _previousVolume > 0.05 ? _previousVolume : 1.0;
            VerticalVolumeSlider.Value = restore;
            PlayerMediaElement.Volume = restore;
            PlayerMediaElement.IsMuted = false;
            UpdateVolumeIcon(restore);
        }
        else
        {
            _previousVolume = VerticalVolumeSlider.Value;
            VerticalVolumeSlider.Value = 0;
            PlayerMediaElement.Volume = 0;
            PlayerMediaElement.IsMuted = true;
            UpdateVolumeIcon(0);
        }
    }

    private void UpdateVolumeIcon(double volume)
    {
        if (volume <= 0.001)
        {
            VolumeIcon.Data = Geometry.Parse("M 1 4 L 4 4 L 7 1 L 7 11 L 4 8 L 1 8 Z M 9 4 L 13 8 M 13 4 L 9 8");
            VolumeIcon.Opacity = 0.5;
        }
        else if (volume < 0.5)
        {
            VolumeIcon.Data = Geometry.Parse("M 1 4 L 4 4 L 7 1 L 7 11 L 4 8 L 1 8 Z M 9 3.5 C 10 4.8 10 7.2 9 8.5");
            VolumeIcon.Opacity = 1.0;
        }
        else
        {
            VolumeIcon.Data = Geometry.Parse("M 1 4 L 4 4 L 7 1 L 7 11 L 4 8 L 1 8 Z M 9 3.5 C 10.5 4.8 10.5 7.2 9 8.5 M 10.5 1.5 C 13 3.5 13 8.5 10.5 10.5");
            VolumeIcon.Opacity = 1.0;
        }
    }

    private void OnToggleFullscreen(object sender, RoutedEventArgs e)
    {
        if (!_isFullscreen)
        {
            _prevWindowState = WindowState;
            _prevWindowStyle = WindowStyle;
            WindowStyle = WindowStyle.None;
            WindowState = WindowState.Maximized;
            _isFullscreen = true;
        }
        else
        {
            WindowStyle = _prevWindowStyle;
            WindowState = _prevWindowState;
            _isFullscreen = false;
        }
    }

    private void OnWindowKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Space)
        {
            OnTogglePlayPause(this, new RoutedEventArgs());
            e.Handled = true;
        }
        else if (e.Key == Key.Escape && _isFullscreen)
        {
            OnToggleFullscreen(this, new RoutedEventArgs());
            e.Handled = true;
        }
    }

    private void OnMediaOpened(object sender, RoutedEventArgs e)
    {
        if (PlayerMediaElement.NaturalDuration.HasTimeSpan && PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds > 0)
        {
            _videoDurationSeconds = (int)PlayerMediaElement.NaturalDuration.TimeSpan.TotalSeconds;
            VideoTimeText.Text = _isPersian
                ? $"۰۰:۰۰ / {ToPersianDigits(FormatDuration(_videoDurationSeconds))}"
                : $"00:00 / {FormatDuration(_videoDurationSeconds)}";
        }
    }

    private void OnMediaEnded(object sender, RoutedEventArgs e)
    {
        _isPlaying = false;
        _playerTimer.Stop();
        ShowPlayerControls();
        PlayerMediaElement.Position = TimeSpan.Zero;
        PlayerMediaElement.Pause();
        PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 10 6 L 0 12 Z");
        _lastScrubberFraction = 0;
        UpdateScrubberVisuals(0);
        VideoPercentText.Text = FormatPercent(0);
        VideoTimeText.Text = _isPersian
            ? $"۰۰:۰۰ / {ToPersianDigits(FormatDuration(_videoDurationSeconds))}"
            : $"00:00 / {FormatDuration(_videoDurationSeconds)}";
        VideoPreviewImage.Visibility = Visibility.Visible;
    }

    private void OnMediaFailed(object? sender, ExceptionRoutedEventArgs e)
    {
        VideoPreviewImage.Visibility = Visibility.Visible;
        _isPlaying = false;
        _playerTimer.Stop();
        PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 10 6 L 0 12 Z");
        AddActivityLog($"Media notice: {e.ErrorException.Message}", LogType.Info);
    }

    // ==================== LANGUAGE & THEME TOGGLES ====================

    private void OnToggleLanguage(object sender, RoutedEventArgs e)
    {
        _isPersian = !_isPersian;
        ApplyLanguage();
    }

    private FontFamily ResolvePersianFont()
    {
        try
        {
            var baseDir = AppDomain.CurrentDomain.BaseDirectory;
            var fontsDir = Path.Combine(baseDir, "Assets", "Fonts");
            if (Directory.Exists(fontsDir))
            {
                var folderUri = new Uri(fontsDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, UriKind.Absolute);
                return new FontFamily(folderUri, "./#Peyda, ./#Yekan Bakh, Segoe UI, Tahoma");
            }
        }
        catch { }

        try
        {
            return new FontFamily(new Uri("pack://application:,,,/ZanburakVideoProcessor;component/Assets/Fonts/"), "./#Peyda, ./#Yekan Bakh, Segoe UI, Tahoma");
        }
        catch { }

        try
        {
            return new FontFamily(new Uri("pack://application:,,,/Assets/Fonts/"), "./#Peyda, ./#Yekan Bakh, Segoe UI, Tahoma");
        }
        catch { }

        return new FontFamily("Peyda, Yekan Bakh, Segoe UI, Tahoma");
    }

    private void ApplyLanguage()
    {
        FlowDirection = _isPersian ? FlowDirection.RightToLeft : FlowDirection.LeftToRight;
        try
        {
            FontFamily = _isPersian
                ? ResolvePersianFont()
                : new FontFamily("Segoe UI, Inter, Arial, sans-serif");
        }
        catch { }

        Title = _isPersian ? "پردازشگر ویدیو (زنبورک)" : "Video Processor (Zanburak)";
        HeaderTitleText.Text = _isPersian ? "پردازشگر ویدیو (زنبورک)" : "Video Processor (Zanburak)";
        LangButtonText.Text = _isPersian ? "English" : "فارسی";
        ThemeButtonText.Text = _isDark
            ? (_isPersian ? "روشن" : "Light")
            : (_isPersian ? "تاریک" : "Dark");

        // Video Mode Switcher Tab
        if (TabTxtRaw != null) TabTxtRaw.Text = _isPersian ? "ویدیوی خام" : "Original Raw";
        if (TabTxtProcessed != null) TabTxtProcessed.Text = _isPersian ? "خروجی پردازش‌شده" : "Processed Video";

        // Modals
        if (ModalLoadingTitle != null) ModalLoadingTitle.Text = _isPersian ? "در حال دریافت اطلاعات..." : "Loading Task Info...";
        if (ModalLoadingSub != null) ModalLoadingSub.Text = _isPersian ? "ارتباط با سرور زنبورک" : "Connecting to Zanburak Cloud";
        if (ModalSuccessTitle != null) ModalSuccessTitle.Text = _isPersian ? "پردازش با موفقیت انجام شد!" : "Processing Completed Successfully!";
        if (ModalSuccessSub != null) ModalSuccessSub.Text = _isPersian ? "تمام خروجی‌های استریم و دانلود بر روی سرور ثبت و فعال شدند." : "All stream and download qualities are live and ready on the server.";
        if (TxtModalWatchVideo != null) TxtModalWatchVideo.Text = _isPersian ? "مشاهده ویدیو" : "Watch Video";
        if (TxtModalClose != null) TxtModalClose.Text = _isPersian ? "بستن" : "Close";

        // Tooltips
        if (SpeedBadgeBorder != null) SpeedBadgeBorder.ToolTip = _isPersian ? "سرعت پخش" : "Playback Speed";
        if (QualityBadgeBorder != null) QualityBadgeBorder.ToolTip = _isPersian ? "انتخاب کیفیت پخش" : "Select Playback Quality";
        if (CardOutputPreview != null) CardOutputPreview.ToolTip = _isPersian ? "کلیک برای پخش خروجی پردازش‌شده" : "Click to view processed video";
        if (FullscreenButton != null) FullscreenButton.ToolTip = _isPersian ? "تمام صفحه" : "Toggle Fullscreen";
        if (PlayPauseButton != null) PlayPauseButton.ToolTip = _isPersian ? "پخش / توقف" : "Play / Pause (Space)";

        // Metrics Headers
        TxtStatUploadTitle.Text = _isPersian ? "سرعت آپلود " : "Upload Speed ";
        TxtStatFpsTitle.Text = _isPersian ? "فریم‌ریت انکود " : "Processing FPS ";

        LblStatElapsed.Text = _isPersian ? "زمان سپری‌شده" : "Elapsed";
        LblStatRemaining.Text = _isPersian ? "تخمین زمان باقی‌مانده" : "Est. Remaining";
        LblStatOutput.Text = _isPersian ? "حجم تخمینی خروجی" : "Est. Output Size";

        // Card Headers
        LblHeaderOutputPreview.Text = _isPersian ? "پیش‌نمایش خروجی نهایی" : "PROCESSED OUTPUT PREVIEW";
        LockStatusLabel.Text = _isCompleted
            ? (_isPersian ? "آماده برای پخش" : "Ready for playback")
            : (string.IsNullOrEmpty(_currentVideoPath) && !_busy)
                ? (_isPersian ? "در انتظار شروع عملیات" : "Waiting for pipeline")
                : (_isPersian ? "قفل تا تکمیل پردازش" : "Locked until completion");

        LblHeaderPipeline.Text = _isPersian ? "مراحل پردازش ویدیو" : "PROCESSING PIPELINE";
        Step1Title.Text = _isPersian ? "آپلود ویدیوی اصلی" : "Original Video Upload";
        Step2Title.Text = _isPersian ? "پردازش ویدیو (مرحله ۲)" : "Video Processing (Stage 2)";
        Step3Title.Text = _isPersian ? "آپلود خروجی استریم" : "Processed Video Upload";

        // Refresh steps with translated strings and Persian digits
        SetStepStatus(1, _step1State, _step1Pct);
        SetStepStatus(2, _step2State, _step2Pct);
        SetStepStatus(3, _step3State, _step3Pct);

        LblHeaderConfig.Text = _isPersian ? "تنظیمات اعمال‌شده (فقط خواندنی)" : "APPLIED CONFIGURATION (READ-ONLY)";
        LblCfgWatermark.Text = _isPersian ? "واترمارک: " : "Watermark: ";
        LblCfgQuality.Text = _isPersian ? "کیفیت استریم: " : "Stream: ";
        LblCfgDownload.Text = _isPersian ? "کیفیت دانلود: " : "Download: ";
        LblCfgFormat.Text = _isPersian ? "فرمت: " : "Format: ";
        LblCfgCodec.Text = _isPersian ? "کدک: " : "Codec: ";
        LblCfgThumbnails.Text = _isPersian ? "تامب‌نیل: " : "Thumbnails: ";
        LblCfgDest.Text = _isPersian ? "مسیر خروجی: " : "Destination path: ";
        PopulateSpeedMenu();

        LblHeaderActivity.Text = _isPersian ? "گزارش زنده فعالیت‌ها" : "LIVE ACTIVITY LOG";

        // Update numbers and badges
        if (!_busy)
        {
            if (string.IsNullOrEmpty(_currentVideoPath))
            {
                StatusBadgeText.Text = _isPersian ? "سیستم آماده • در انتظار تسک" : "System Idle • Waiting for Task";
                PlaceholderTitleText.Text = _isPersian ? "هیچ ویدیویی انتخاب نشده است" : "No Video Loaded";
                PlaceholderSubText.Text = _isPersian
                    ? "برای انتخاب فایل ویدیو کلیک کنید یا در انتظار دریافت تسک از سرور بمانید"
                    : "Click here to choose a video file or wait for task assignment";
                VideoFileNameText.Text = _isPersian ? "فایلی بارگذاری نشده است" : "No file loaded";
                VideoMetaText.Text = _isPersian ? "-- • -- فریم/ثانیه • -- مگابایت • --" : "-- • -- fps • -- MB • --";
                StatElapsed.Text = _isPersian ? "۰۰:۰۰" : "00:00";
                StatRemaining.Text = "--:--";
                ThumbProgressPct.Text = FormatPercent(0);
                VideoPercentText.Text = FormatPercent(0);
                VideoTimeText.Text = _isPersian ? "۰۰:۰۰ / ۰۰:۰۰" : "00:00 / 00:00";
            }
            else
            {
                StatusBadgeText.Text = _isPersian ? "ویدیو بارگذاری شد • آماده پردازش" : "Video Loaded • Ready";
                VideoPercentText.Text = FormatPercent((int)Math.Round(_lastScrubberFraction * 100));
            }
        }
    }

    private void OnToggleTheme(object sender, RoutedEventArgs e)
    {
        _isDark = !_isDark;
        ApplyTheme();
    }

    private void ApplyTheme()
    {
        var converter = new BrushConverter();
        if (_isDark)
        {
            // Dark Theme Palette - Soft dark background + clearly elevated slate cards for high readability
            Background = (Brush)converter.ConvertFromString("#0B0F19")!;
            HeaderTitleText.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;

            // Lighter, clearly defined dark slate panels for distinct separation and high contrast
            var cardDarkBg = (Brush)converter.ConvertFromString("#1E293B")!;
            var cardDarkBorder = (Brush)converter.ConvertFromString("#384964")!;

            CardPipeline.Background = cardDarkBg; CardPipeline.BorderBrush = cardDarkBorder;
            CardConfig.Background = cardDarkBg; CardConfig.BorderBrush = cardDarkBorder;
            CardActivity.Background = cardDarkBg; CardActivity.BorderBrush = cardDarkBorder;
            CardOutputPreview.Background = cardDarkBg; CardOutputPreview.BorderBrush = cardDarkBorder;

            LockStatusBox.Background = (Brush)converter.ConvertFromString("#162032")!;
            LockStatusBox.BorderBrush = cardDarkBorder;
            LockStatusLabel.Foreground = (Brush)converter.ConvertFromString("#CBD5E1")!;
            LockIconPath.Fill = (Brush)converter.ConvertFromString("#94A3B8")!;

            // Header Buttons
            LangButton.Background = cardDarkBg;
            LangButton.BorderBrush = cardDarkBorder;
            LangButtonText.Foreground = (Brush)converter.ConvertFromString("#F8FAFC")!;
            LangIconPath.Stroke = (Brush)converter.ConvertFromString("#CBD5E1")!;

            ThemeButton.Background = cardDarkBg;
            ThemeButton.BorderBrush = cardDarkBorder;
            ThemeButtonText.Foreground = (Brush)converter.ConvertFromString("#F8FAFC")!;
            ThemeButtonText.Text = _isPersian ? "روشن" : "Light";
            ThemeIconPath.Data = Geometry.Parse("M 12 7 C 9.24 7 7 9.24 7 12 C 7 14.76 9.24 17 12 17 C 14.76 17 17 14.76 17 12 C 17 9.24 14.76 7 12 7 Z M 2 13 L 4 13 C 4.55 13 5 12.55 5 12 C 5 11.45 4.55 11 4 11 L 2 11 C 1.45 11 1 11.45 1 12 C 1 12.55 1.45 13 2 13 Z M 20 13 L 22 13 C 22.55 13 23 12.55 23 12 C 23 11.45 22.55 11 22 11 L 20 11 C 19.45 11 19 11.45 19 12 C 19 12.55 19.45 13 20 13 Z M 11 2 L 11 4 C 11 4.55 11.45 5 12 5 C 12.55 5 13 4.55 13 4 L 13 2 C 13 1.45 12.55 1 12 1 C 11.45 1 11 1.45 11 2 Z M 11 20 L 11 22 C 11 22.55 11.45 23 12 23 C 12.55 23 13 22.55 13 22 L 13 20 C 13 19.45 12.55 19 12 19 C 11.45 19 11 19.45 11 20 Z M 5.99 4.58 C 5.6 4.19 4.96 4.19 4.58 4.58 C 4.19 4.97 4.19 5.61 4.58 6 L 5.64 7.06 C 6.03 7.45 6.67 7.45 7.06 7.06 C 7.45 6.67 7.45 6.03 7.06 5.64 L 5.99 4.58 Z M 18.36 16.95 C 17.97 16.56 17.33 16.56 16.94 16.95 C 16.55 17.34 16.55 17.98 16.94 18.37 L 18 19.43 C 18.39 19.82 19.03 19.82 19.42 19.43 C 19.81 19.04 19.81 18.4 19.42 18.01 L 18.36 16.95 Z M 19.42 5.99 C 19.81 5.6 19.81 4.96 19.42 4.58 C 19.03 4.19 18.39 4.19 18 4.58 L 16.94 5.64 C 16.55 6.03 16.55 6.67 16.94 7.06 C 17.33 7.45 17.97 7.45 18.36 7.06 L 19.42 5.99 Z M 7.06 18.36 C 6.67 17.97 6.03 17.97 5.64 18.36 L 4.58 19.42 C 4.19 19.81 4.19 20.45 4.58 20.84 C 4.97 21.23 5.61 21.23 6 20.84 L 7.06 19.78 C 7.45 19.39 7.45 18.75 7.06 18.36 Z");
            ThemeIconPath.Fill = (Brush)converter.ConvertFromString("#FCD34D")!;
            VideoOuterBorder.BorderBrush = cardDarkBorder;

            // Metrics and left column texts
            VideoFileNameText.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            VideoMetaText.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;
            StatUploadSpeed.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            StatFps.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            StatElapsed.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            StatRemaining.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            StatOutputSize.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            LblStatElapsed.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;
            LblStatRemaining.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;
            LblStatOutput.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;

            // Clear, bright card headers for readability
            LblHeaderPipeline.Foreground = (Brush)converter.ConvertFromString("#E2E8F0")!;
            LblHeaderConfig.Foreground = (Brush)converter.ConvertFromString("#E2E8F0")!;
            LblHeaderActivity.Foreground = (Brush)converter.ConvertFromString("#E2E8F0")!;
            LblHeaderOutputPreview.Foreground = (Brush)converter.ConvertFromString("#E2E8F0")!;

            Step1Title.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            Step2Title.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
            Step3Title.Foreground = (Brush)converter.ConvertFromString("#CBD5E1")!;
            Step1Connector.Stroke = (Brush)converter.ConvertFromString("#384964")!;
            Step2Connector.Stroke = (Brush)converter.ConvertFromString("#384964")!;
            Step1PendingIcon.BorderBrush = (Brush)converter.ConvertFromString("#475569")!;
            Step2PendingIcon.BorderBrush = (Brush)converter.ConvertFromString("#475569")!;
            Step3PendingIcon.BorderBrush = (Brush)converter.ConvertFromString("#475569")!;
            UpdateStepSpinnersTheme(isDark: true);

            Step1Bar.Background = (Brush)converter.ConvertFromString("#334155")!;
            Step2Bar.Background = (Brush)converter.ConvertFromString("#334155")!;
            Step3Bar.Background = (Brush)converter.ConvertFromString("#334155")!;

            // Placeholder in dark
            PlaceholderIconBorder.Background = (Brush)converter.ConvertFromString("#141E33")!;
            PlaceholderIconBorder.BorderBrush = (Brush)converter.ConvertFromString("#253556")!;
            PlaceholderTitleText.Foreground = (Brush)converter.ConvertFromString("#F1F5F9")!;
            PlaceholderSubText.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;

            // Re-apply step percentages so colors match dark mode
            SetStepStatus(1, _step1State, _step1Pct);
            SetStepStatus(2, _step2State, _step2Pct);
            SetStepStatus(3, _step3State, _step3Pct);

            // High contrast Config Pills in dark
            var darkPillBg = (Brush)converter.ConvertFromString("#162032")!;
            var darkPillBorder = (Brush)converter.ConvertFromString("#2563EB")!;
            var darkPillText = (Brush)converter.ConvertFromString("#93C5FD")!;
            PillWatermark.Background = darkPillBg; PillWatermark.BorderBrush = darkPillBorder;
            PillQuality.Background = darkPillBg; PillQuality.BorderBrush = darkPillBorder;
            PillDownload.Background = darkPillBg; PillDownload.BorderBrush = darkPillBorder;
            PillFormat.Background = darkPillBg; PillFormat.BorderBrush = darkPillBorder;
            PillCodec.Background = darkPillBg; PillCodec.BorderBrush = darkPillBorder;
            PillThumbnails.Background = darkPillBg; PillThumbnails.BorderBrush = darkPillBorder;

            TxtWatermarkLabel.Foreground = darkPillText;
            TxtQualityLabel.Foreground = darkPillText;
            TxtDownloadLabel.Foreground = darkPillText;
            TxtFormatLabel.Foreground = darkPillText;
            TxtCodecLabel.Foreground = darkPillText;
            TxtThumbnailsLabel.Foreground = darkPillText;

            if (_task?.Watermark?.Enabled == true)
            {
                SetWatermarkPreview(_task.Watermark, _cachedWatermarkImagePath);
            }
            else
            {
                WatermarkLiveBadge.Background = (Brush)converter.ConvertFromString("#0B0F19")!;
                WatermarkLiveBadge.BorderBrush = darkPillBorder;
                WatermarkLiveBadge.BorderThickness = new Thickness(1);
            }

            // Destination Path in Dark Mode (Pure visible white)
            LblCfgDest.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;
            ConfigDestPath.Foreground = (Brush)converter.ConvertFromString("#F8FAFC")!;
            ConfigFolderIcon.Stroke = (Brush)converter.ConvertFromString("#94A3B8")!;
            ConfigLockIcon.Fill = (Brush)converter.ConvertFromString("#94A3B8")!;

            // Modals in Dark Mode
            if (ModalLoadingCard != null)
            {
                ModalLoadingCard.Background = cardDarkBg;
                ModalLoadingCard.BorderBrush = cardDarkBorder;
                ModalLoadingTitle.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
                ModalLoadingSub.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;

                ModalSuccessCard.Background = cardDarkBg;
                ModalSuccessCard.BorderBrush = cardDarkBorder;
                ModalSuccessTitle.Foreground = (Brush)converter.ConvertFromString("#FFFFFF")!;
                ModalSuccessSub.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;
                BtnModalClose.Background = (Brush)converter.ConvertFromString("#334155")!;
                BtnModalClose.BorderBrush = (Brush)converter.ConvertFromString("#475569")!;
                TxtModalClose.Foreground = (Brush)converter.ConvertFromString("#E2E8F0")!;
            }

            // Update existing activity logs
            UpdateActivityLogsTheme(isDark: true);
        }
        else
        {
            // Light Theme Palette
            Background = (Brush)converter.ConvertFromString("#F1F4F9")!;
            HeaderTitleText.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;

            CardPipeline.Background = Brushes.White;
            CardPipeline.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;

            CardConfig.Background = Brushes.White;
            CardConfig.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;

            CardActivity.Background = Brushes.White;
            CardActivity.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;

            CardOutputPreview.Background = Brushes.White;
            CardOutputPreview.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;

            LockStatusBox.Background = (Brush)converter.ConvertFromString("#F8FAFC")!;
            LockStatusBox.BorderBrush = (Brush)converter.ConvertFromString("#CBD5E1")!;
            LockStatusLabel.Foreground = (Brush)converter.ConvertFromString("#64748B")!;
            LockIconPath.Fill = (Brush)converter.ConvertFromString("#64748B")!;

            // Header Buttons
            LangButton.Background = Brushes.White;
            LangButton.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;
            LangButtonText.Foreground = (Brush)converter.ConvertFromString("#334155")!;
            LangIconPath.Stroke = (Brush)converter.ConvertFromString("#475569")!;

            ThemeButton.Background = Brushes.White;
            ThemeButton.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;
            ThemeButtonText.Foreground = (Brush)converter.ConvertFromString("#334155")!;
            ThemeButtonText.Text = _isPersian ? "تاریک" : "Dark";
            ThemeIconPath.Data = Geometry.Parse("M 21 12.79 A 9 9 0 1 1 11.21 3 A 7 7 0 0 0 21 12.79 Z");
            ThemeIconPath.Fill = (Brush)converter.ConvertFromString("#475569")!;
            VideoOuterBorder.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;

            VideoFileNameText.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            VideoMetaText.Foreground = (Brush)converter.ConvertFromString("#64748B")!;
            StatUploadSpeed.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            StatFps.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            StatElapsed.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            StatRemaining.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            StatOutputSize.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            LblStatElapsed.Foreground = (Brush)converter.ConvertFromString("#64748B")!;
            LblStatRemaining.Foreground = (Brush)converter.ConvertFromString("#64748B")!;
            LblStatOutput.Foreground = (Brush)converter.ConvertFromString("#64748B")!;

            LblHeaderPipeline.Foreground = (Brush)converter.ConvertFromString("#475569")!;
            LblHeaderConfig.Foreground = (Brush)converter.ConvertFromString("#475569")!;
            LblHeaderActivity.Foreground = (Brush)converter.ConvertFromString("#475569")!;
            LblHeaderOutputPreview.Foreground = (Brush)converter.ConvertFromString("#475569")!;

            Step1Title.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            Step2Title.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            Step3Title.Foreground = (Brush)converter.ConvertFromString("#475569")!;
            Step1Connector.Stroke = (Brush)converter.ConvertFromString("#CBD5E1")!;
            Step2Connector.Stroke = (Brush)converter.ConvertFromString("#CBD5E1")!;
            Step1PendingIcon.BorderBrush = (Brush)converter.ConvertFromString("#CBD5E1")!;
            Step2PendingIcon.BorderBrush = (Brush)converter.ConvertFromString("#CBD5E1")!;
            Step3PendingIcon.BorderBrush = (Brush)converter.ConvertFromString("#CBD5E1")!;
            UpdateStepSpinnersTheme(isDark: false);

            Step1Bar.Background = (Brush)converter.ConvertFromString("#E2E8F0")!;
            Step2Bar.Background = (Brush)converter.ConvertFromString("#E2E8F0")!;
            Step3Bar.Background = (Brush)converter.ConvertFromString("#F1F5F9")!;

            // Placeholder in light
            PlaceholderIconBorder.Background = (Brush)converter.ConvertFromString("#141E33")!;
            PlaceholderIconBorder.BorderBrush = (Brush)converter.ConvertFromString("#253556")!;
            PlaceholderTitleText.Foreground = (Brush)converter.ConvertFromString("#F1F5F9")!;
            PlaceholderSubText.Foreground = (Brush)converter.ConvertFromString("#94A3B8")!;

            SetStepStatus(1, _step1State, _step1Pct);
            SetStepStatus(2, _step2State, _step2Pct);
            SetStepStatus(3, _step3State, _step3Pct);

            // Config Pills in light
            var lightPillBg = (Brush)converter.ConvertFromString("#EFF6FF")!;
            var lightPillBorder = (Brush)converter.ConvertFromString("#BFDBFE")!;
            var lightPillText = (Brush)converter.ConvertFromString("#1E40AF")!;
            PillWatermark.Background = lightPillBg; PillWatermark.BorderBrush = lightPillBorder;
            PillQuality.Background = lightPillBg; PillQuality.BorderBrush = lightPillBorder;
            PillDownload.Background = lightPillBg; PillDownload.BorderBrush = lightPillBorder;
            PillFormat.Background = lightPillBg; PillFormat.BorderBrush = lightPillBorder;
            PillCodec.Background = lightPillBg; PillCodec.BorderBrush = lightPillBorder;
            PillThumbnails.Background = lightPillBg; PillThumbnails.BorderBrush = lightPillBorder;

            TxtWatermarkLabel.Foreground = lightPillText;
            TxtQualityLabel.Foreground = lightPillText;
            TxtDownloadLabel.Foreground = lightPillText;
            TxtFormatLabel.Foreground = lightPillText;
            TxtCodecLabel.Foreground = lightPillText;
            TxtThumbnailsLabel.Foreground = lightPillText;

            if (_task?.Watermark?.Enabled == true)
            {
                SetWatermarkPreview(_task.Watermark, _cachedWatermarkImagePath);
            }
            else
            {
                WatermarkLiveBadge.Background = (Brush)converter.ConvertFromString("#CC111827")!;
                WatermarkLiveBadge.BorderThickness = new Thickness(0);
            }

            LblCfgDest.Foreground = (Brush)converter.ConvertFromString("#475569")!;
            ConfigDestPath.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
            ConfigFolderIcon.Stroke = (Brush)converter.ConvertFromString("#64748B")!;
            ConfigLockIcon.Fill = (Brush)converter.ConvertFromString("#94A3B8")!;

            // Modals in Light Mode
            if (ModalLoadingCard != null)
            {
                ModalLoadingCard.Background = Brushes.White;
                ModalLoadingCard.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;
                ModalLoadingTitle.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
                ModalLoadingSub.Foreground = (Brush)converter.ConvertFromString("#64748B")!;

                ModalSuccessCard.Background = Brushes.White;
                ModalSuccessCard.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;
                ModalSuccessTitle.Foreground = (Brush)converter.ConvertFromString("#0F172A")!;
                ModalSuccessSub.Foreground = (Brush)converter.ConvertFromString("#64748B")!;
                BtnModalClose.Background = Brushes.White;
                BtnModalClose.BorderBrush = (Brush)converter.ConvertFromString("#E2E8F0")!;
                TxtModalClose.Foreground = (Brush)converter.ConvertFromString("#475569")!;
            }

            UpdateActivityLogsTheme(isDark: false);
        }
    }

    private void UpdateActivityLogsTheme(bool isDark)
    {
        var converter = new BrushConverter();
        var textBrush = (Brush)converter.ConvertFromString(isDark ? "#E2E8F0" : "#334155")!;

        foreach (var child in ActivityLogContainer.Children)
        {
            if (child is Grid grid)
            {
                foreach (var elem in grid.Children)
                {
                    if (elem is TextBlock tb)
                    {
                        tb.Foreground = textBrush;
                    }
                }
            }
            else if (child is Border pill && pill == _currentActiveLogPill)
            {
                pill.Background = (Brush)converter.ConvertFromString(isDark ? "#1E3A8A" : "#EFF6FF")!;
                pill.BorderBrush = (Brush)converter.ConvertFromString(isDark ? "#3B82F6" : "#DBEAFE")!;
                if (_currentActiveLogText != null)
                {
                    _currentActiveLogText.Foreground = (Brush)converter.ConvertFromString(isDark ? "#BFDBFE" : "#1D4ED8")!;
                }
            }
        }
    }

    private void UpdateStepSpinnersTheme(bool isDark)
    {
        var converter = new BrushConverter();
        var bgBrush = (Brush)converter.ConvertFromString(isDark ? "#1E293B" : "#EFF6FF")!;
        var dotBrush = (Brush)converter.ConvertFromString(isDark ? "#60A5FA" : "#2563EB")!;

        Step1SpinningIcon.Background = bgBrush;
        Step2SpinningIcon.Background = bgBrush;
        Step3SpinningIcon.Background = bgBrush;

        Step1Dot1.Fill = dotBrush; Step1Dot2.Fill = dotBrush; Step1Dot3.Fill = dotBrush; Step1Dot4.Fill = dotBrush;
        Step1Dot5.Fill = dotBrush; Step1Dot6.Fill = dotBrush; Step1Dot7.Fill = dotBrush; Step1Dot8.Fill = dotBrush;

        Step2Dot1.Fill = dotBrush; Step2Dot2.Fill = dotBrush; Step2Dot3.Fill = dotBrush; Step2Dot4.Fill = dotBrush;
        Step2Dot5.Fill = dotBrush; Step2Dot6.Fill = dotBrush; Step2Dot7.Fill = dotBrush; Step2Dot8.Fill = dotBrush;

        Step3Dot1.Fill = dotBrush; Step3Dot2.Fill = dotBrush; Step3Dot3.Fill = dotBrush; Step3Dot4.Fill = dotBrush;
        Step3Dot5.Fill = dotBrush; Step3Dot6.Fill = dotBrush; Step3Dot7.Fill = dotBrush; Step3Dot8.Fill = dotBrush;
    }

    // ==================== VIDEO FILE LOADING & POSTER EXTRACTION ====================

    private async Task LoadVideoFileAsync(string filePath, bool autoPlay = false)
    {
        if (!File.Exists(filePath)) return;
        _currentVideoPath = filePath;
        _rawVideoPath = filePath;
        _activeVideoMode = VideoPlaybackMode.Raw;
        SaveLastDirectory(Path.GetDirectoryName(filePath));

        VideoFileNameText.Text = Path.GetFileName(filePath);
        VideoPlaceholder.Visibility = Visibility.Collapsed;
        VideoPreviewImage.Visibility = Visibility.Visible;
        PreviewThumbPlaceholder.Visibility = Visibility.Collapsed;
        PreviewThumbImage.Visibility = Visibility.Visible;

        if (_ffmpeg != null && _encoder != null)
        {
            var probe = _encoder.Probe(filePath);
            _videoDurationSeconds = probe.Duration > 0 ? probe.Duration : 165;
            _totalInputSizeBytes = probe.FileSizeBytes > 0 ? probe.FileSizeBytes : 1524629504;

            var resLabel = probe.Height >= 2160 ? "4K" : probe.Height >= 1440 ? "2K" : probe.Height >= 1080 ? "1080p" : $"{probe.Height}p";
            var formattedSize = FormatBytes(_totalInputSizeBytes);
            VideoMetaText.Text = _isPersian
                ? $"{ToPersianDigits(probe.Width.ToString())} × {ToPersianDigits(probe.Height.ToString())} ({resLabel}) • {ToPersianDigits(probe.Fps.ToString("0"))} fps • {formattedSize} • {probe.Codec}"
                : $"{probe.Width} × {probe.Height} ({resLabel}) • {probe.Fps:0} fps • {formattedSize} • {probe.Codec}";

            VideoTimeText.Text = _isPersian
                ? $"۰۰:۰۰ / {ToPersianDigits(FormatDuration(_videoDurationSeconds))}"
                : $"00:00 / {FormatDuration(_videoDurationSeconds)}";

            StatOutputSize.Text = FormatBytes((long)(_totalInputSizeBytes * 0.28));

            // Extract real poster frame from video using FFmpeg
            var tempFolder = Path.Combine(Path.GetTempPath(), "zanburak_preview");
            Directory.CreateDirectory(tempFolder);
            var framePath = Path.Combine(tempFolder, $"poster_{DateTime.UtcNow.Ticks}.jpg");

            var atSec = _videoDurationSeconds > 3 ? Math.Min(3.0, _videoDurationSeconds * 0.1) : 0.5;
            var extracted = await _encoder.ExtractFrameAsync(filePath, framePath, atSec);
            if (extracted != null && File.Exists(extracted))
            {
                SetPosterImage(extracted);
            }
        }
        else
        {
            VideoFileNameText.Text = Path.GetFileName(filePath);
        }

        PlayerMediaElement.Source = new Uri(filePath, UriKind.Absolute);
        PlayerMediaElement.Position = TimeSpan.Zero;
        _lastScrubberFraction = 0;
        UpdateScrubberVisuals(0);
        VideoPercentText.Text = FormatPercent(0);

        StartScrubberThumbnailsGeneration(filePath, _videoDurationSeconds);

        AddActivityLog(_isPersian ? $"فایل ویدیوی جدید بارگذاری شد: {Path.GetFileName(filePath)}" : $"Loaded video file: {Path.GetFileName(filePath)}", LogType.Success);

        if (autoPlay)
        {
            OnTogglePlayPause(this, new RoutedEventArgs());
        }
    }

    private void SetPosterImage(string imagePath)
    {
        try
        {
            var bitmap = new BitmapImage();
            bitmap.BeginInit();
            bitmap.CacheOption = BitmapCacheOption.OnLoad;
            bitmap.UriSource = new Uri(imagePath, UriKind.Absolute);
            bitmap.EndInit();
            bitmap.Freeze();

            VideoPreviewImage.Source = bitmap;
            PreviewThumbImage.Source = bitmap;
            _scrubberFrameCache[0] = bitmap;
            ScrubberPreviewThumb.Source = bitmap;
            VideoPreviewImage.Visibility = Visibility.Visible;
            PreviewThumbImage.Visibility = Visibility.Visible;
            VideoPlaceholder.Visibility = Visibility.Collapsed;
            PreviewThumbPlaceholder.Visibility = Visibility.Collapsed;
        }
        catch { }
    }

    private void StartScrubberThumbnailsGeneration(string filePath, int durationSeconds)
    {
        _thumbGenCts?.Cancel();
        _thumbGenCts?.Dispose();
        _thumbGenCts = new CancellationTokenSource();
        var token = _thumbGenCts.Token;

        _lastRequestedSecond = -1;

        var oldDir = _thumbsTempDir;
        if (!string.IsNullOrEmpty(oldDir) && Directory.Exists(oldDir))
        {
            Task.Run(() =>
            {
                try { Directory.Delete(oldDir, true); } catch { }
            });
        }

        _thumbsTempDir = Path.Combine(Path.GetTempPath(), "ZanburakThumbs", Guid.NewGuid().ToString("N"));
        try { Directory.CreateDirectory(_thumbsTempDir); } catch { }

        if (durationSeconds <= 60) _thumbIntervalSeconds = 1;
        else if (durationSeconds <= 300) _thumbIntervalSeconds = 2;
        else if (durationSeconds <= 1200) _thumbIntervalSeconds = 5;
        else _thumbIntervalSeconds = 10;

        var thumbsDir = _thumbsTempDir;
        var encoder = _encoder;
        if (encoder == null) return;

        Task.Run(async () =>
        {
            try
            {
                var pattern = Path.Combine(thumbsDir, "thumb_%05d.jpg");
                var ok = await encoder.GenerateThumbnailGalleryAsync(filePath, pattern, _thumbIntervalSeconds, 160, 90, token);
                if (ok && !token.IsCancellationRequested && Directory.Exists(thumbsDir))
                {
                    var files = Directory.GetFiles(thumbsDir, "thumb_*.jpg").OrderBy(f => f).ToList();
                    for (int i = 0; i < files.Count; i++)
                    {
                        if (token.IsCancellationRequested) break;
                        int sec = i * _thumbIntervalSeconds;
                        if (!_scrubberFrameCache.ContainsKey(sec))
                        {
                            var bmp = LoadFrozenBitmap(files[i]);
                            if (bmp != null)
                            {
                                _scrubberFrameCache[sec] = bmp;
                            }
                        }
                    }
                }
            }
            catch { }
        }, token);
    }

    protected override void OnClosed(EventArgs e)
    {
        base.OnClosed(e);
        _thumbGenCts?.Cancel();
        _onDemandThumbCts?.Cancel();
        if (!string.IsNullOrEmpty(_thumbsTempDir) && Directory.Exists(_thumbsTempDir))
        {
            try { Directory.Delete(_thumbsTempDir, true); } catch { }
        }
    }

    private async void OnPickSourceFile(object sender, RoutedEventArgs e)
    {
        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = _isPersian ? "انتخاب فایل ویدیو" : "Select Video File",
            Filter = "Video Files (*.mp4;*.mov;*.mkv;*.webm;*.avi)|*.mp4;*.mov;*.mkv;*.webm;*.avi|All Files (*.*)|*.*",
            RestoreDirectory = true,
        };

        var lastDir = LoadLastDirectory();
        if (!string.IsNullOrWhiteSpace(lastDir) && Directory.Exists(lastDir))
        {
            ofd.InitialDirectory = lastDir;
        }

        if (ofd.ShowDialog(this) == true && File.Exists(ofd.FileName))
        {
            await LoadVideoFileAsync(ofd.FileName, autoPlay: true);
            SetStatusBadge(_isPersian ? "ویدیو بارگذاری شد • آماده پردازش" : "Video Loaded • Ready", true, "#166534", "#DCFCE7", "#16A34A");
        }
    }

    // ==================== MODALS & CIRCULAR PROGRESS ====================

    private void UpdateThumbProgressArc(double percent)
    {
        Dispatcher.Invoke(() =>
        {
            var pctClamped = Math.Clamp(percent, 0, 100);
            ThumbProgressPct.Text = FormatPercent((int)Math.Round(pctClamped));
            if (pctClamped <= 0.5)
            {
                ThumbProgressArc.Data = Geometry.Empty;
                return;
            }
            if (pctClamped >= 99.5)
            {
                ThumbProgressArc.Data = new EllipseGeometry(new Point(13, 13), 10.5, 10.5);
                return;
            }
            var angle = (pctClamped / 100.0) * 360.0;
            var rad = (angle - 90.0) * Math.PI / 180.0;
            var r = 10.5;
            var cx = 13.0;
            var cy = 13.0;
            var x = cx + r * Math.Cos(rad);
            var y = cy + r * Math.Sin(rad);
            var fig = new PathFigure { StartPoint = new Point(cx, cy - r), IsClosed = false };
            fig.Segments.Add(new ArcSegment
            {
                Point = new Point(x, y),
                Size = new Size(r, r),
                IsLargeArc = angle > 180.0,
                SweepDirection = SweepDirection.Clockwise
            });
            var geom = new PathGeometry();
            geom.Figures.Add(fig);
            ThumbProgressArc.Data = geom;
        });
    }

    private void ShowLoadingModal()
    {
        Dispatcher.Invoke(() =>
        {
            ModalSuccessCard.Visibility = Visibility.Collapsed;
            ModalLoadingCard.Visibility = Visibility.Visible;
            ModalOverlay.Visibility = Visibility.Visible;
            MainShell.Effect = new BlurEffect { Radius = 16 };
        });
    }

    private void HideLoadingModal()
    {
        Dispatcher.Invoke(() =>
        {
            ModalLoadingCard.Visibility = Visibility.Collapsed;
            if (ModalSuccessCard.Visibility != Visibility.Visible)
            {
                ModalOverlay.Visibility = Visibility.Collapsed;
                MainShell.Effect = null;
            }
        });
    }

    private void ShowSuccessModal()
    {
        Dispatcher.Invoke(() =>
        {
            ModalLoadingCard.Visibility = Visibility.Collapsed;
            ModalSuccessCard.Visibility = Visibility.Visible;
            ModalOverlay.Visibility = Visibility.Visible;
            MainShell.Effect = new BlurEffect { Radius = 16 };

            var scaleAnim = new DoubleAnimation
            {
                From = 0.2,
                To = 1.0,
                Duration = TimeSpan.FromMilliseconds(550),
                EasingFunction = new ElasticEase { Oscillations = 1, Springiness = 4, EasingMode = EasingMode.EaseOut }
            };
            SuccessCheckScale.BeginAnimation(ScaleTransform.ScaleXProperty, scaleAnim);
            SuccessCheckScale.BeginAnimation(ScaleTransform.ScaleYProperty, scaleAnim);
        });
    }

    private void HideSuccessModal()
    {
        Dispatcher.Invoke(() =>
        {
            ModalSuccessCard.Visibility = Visibility.Collapsed;
            ModalOverlay.Visibility = Visibility.Collapsed;
            MainShell.Effect = null;
        });
    }

    private void OnModalWatchVideoClicked(object sender, RoutedEventArgs e)
    {
        HideSuccessModal();
        SwitchToProcessedVideo();
    }

    private void OnModalCloseClicked(object sender, RoutedEventArgs e)
    {
        HideSuccessModal();
    }

    private void OnModalBackdropClicked(object sender, MouseButtonEventArgs e)
    {
        if (ModalSuccessCard.Visibility == Visibility.Visible)
        {
            HideSuccessModal();
        }
    }

    // ==================== TASK PROCESSING PIPELINE ====================

    private void OnTimerTick(object? sender, EventArgs e)
    {
        if (!_busy) return;
        var elapsed = _stopwatch.Elapsed;
        StatElapsed.Text = _isPersian
            ? $"{ToPersianDigits(elapsed.Minutes.ToString("00"))}:{ToPersianDigits(elapsed.Seconds.ToString("00"))}"
            : $"{elapsed.Minutes:00}:{elapsed.Seconds:00}";

        var totalProgress = (Step1Bar.Value * 0.3) + (Step2Bar.Value * 0.5) + (Step3Bar.Value * 0.2);
        if (totalProgress > 2)
        {
            var totalEstimatedSeconds = elapsed.TotalSeconds * (100.0 / totalProgress);
            var remainingSeconds = Math.Max(0, totalEstimatedSeconds - elapsed.TotalSeconds);
            var rem = TimeSpan.FromSeconds(remainingSeconds);
            StatRemaining.Text = _isPersian
                ? $"{ToPersianDigits(rem.Minutes.ToString("00"))}:{ToPersianDigits(rem.Seconds.ToString("00"))}"
                : $"{rem.Minutes:00}:{rem.Seconds:00}";
        }

        if (_encoder != null && _encoder.LastReportedFps > 0)
        {
            StatFps.Text = _isPersian
                ? $"{ToPersianDigits(_encoder.LastReportedFps.ToString("0.0"))} fps"
                : $"{_encoder.LastReportedFps:0.0} fps";
        }
    }

    private async Task StartTaskPipelineAsync()
    {
        if (_busy) return;
        _busy = true;
        _stopwatch.Restart();
        _uiTimer.Start();

        ActivityLogContainer.Children.Clear();
        SetStatusBadge(_isPersian ? "در حال اتصال به سرور..." : "Connecting to Server...", true, "#1E40AF", "#DBEAFE", "#2563EB");
        AddActivityLog(_isPersian ? "در حال برقراری ارتباط با سرور زنبورک..." : "Connecting to Zanburak server...", LogType.Info);
        ShowLoadingModal();

        try
        {
            using var client = new BackendClient(_apiHint);
            _task = await client.ClaimAsync(_taskId!, CancellationToken.None);
            ApplyTaskMeta(_task);
            await client.ReportProgressAsync(_task, "claimed", 0, 0);
            HideLoadingModal();

            await RunLivePipelineAsync();
        }
        catch (Exception ex)
        {
            HideLoadingModal();
            Fail(ex.Message);
        }
    }

    private void ApplyTaskMeta(TaskPayload task)
    {
        var fileName = string.IsNullOrWhiteSpace(task.Raw.Filename) ? "video.mp4" : task.Raw.Filename;
        VideoFileNameText.Text = fileName;

        // Configuration Pills & Live Watermark Preview
        _cachedWatermarkImagePath = null;
        SetWatermarkPreview(task.Watermark);

        if (task.Watermark.Enabled && string.Equals(task.Watermark.Type, "image", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(task.WatermarkImageUrl))
        {
            _ = Task.Run(async () =>
            {
                try
                {
                    var workRoot = Path.Combine(Path.GetTempPath(), "zanburak-local", task.PublicId);
                    Directory.CreateDirectory(workRoot);
                    var wmFile = Path.Combine(workRoot, "watermark.png");
                    using var client = new BackendClient(_apiHint);
                    await client.DownloadWatermarkAsync(task, wmFile, CancellationToken.None);
                    if (File.Exists(wmFile))
                    {
                        _cachedWatermarkImagePath = wmFile;
                        Dispatcher.Invoke(() => SetWatermarkPreview(task.Watermark, wmFile));
                    }
                }
                catch { }
            });
        }

        if (task.StreamQualities.Count > 0 && task.Outputs.Contains("stream"))
        {
            PillQuality.Visibility = Visibility.Visible;
            ConfigQualityText.Text = string.Join(", ", task.StreamQualities.Select(q => q + "p"));
        }
        else if (task.Outputs.Contains("stream"))
        {
            PillQuality.Visibility = Visibility.Visible;
            ConfigQualityText.Text = "1080p";
        }
        else
        {
            PillQuality.Visibility = Visibility.Collapsed;
        }

        if (task.DownloadQualities.Count > 0 && task.Outputs.Contains("download"))
        {
            PillDownload.Visibility = Visibility.Visible;
            ConfigDownloadText.Text = string.Join(", ", task.DownloadQualities.Select(q => q + "p"));
        }
        else
        {
            PillDownload.Visibility = Visibility.Collapsed;
        }

        ConfigFormatText.Text = task.Outputs.Count > 0 ? string.Join(" + ", task.Outputs).ToUpperInvariant() : "MP4";
        ConfigCodecText.Text = "H.264";
        ConfigDestPath.Text = _isPersian ? "سرور زنبورک (آپلود امن)" : "Zanburak Cloud (Secure Direct)";

        if (task.ThumbnailsEnabled)
        {
            PillThumbnails.Visibility = Visibility.Visible;
            ConfigThumbnailsText.Text = _isPersian ? "فعال" : "Enabled";
            AddActivityLog(_isPersian ? "پیش‌نمایش تامب‌نیل ویدیو فعال شد" : "Scrubbing thumbnails enabled", LogType.Info);
        }
        else
        {
            PillThumbnails.Visibility = Visibility.Collapsed;
        }

        AddActivityLog(_isPersian ? $"اطلاعات تسک دریافت شد: {task.Title}" : $"Task claimed: {task.Title}", LogType.Info);
        if (task.Watermark.Enabled)
        {
            var wmLabel = string.IsNullOrWhiteSpace(task.Watermark.Text) ? "Image" : $"\"{task.Watermark.Text}\"";
            AddActivityLog(_isPersian ? $"تنظیمات واترمارک {wmLabel} اعمال گردید" : $"Watermark {wmLabel} applied", LogType.Info);
        }
    }

    private void SetWatermarkPreview(WatermarkInfo wm, string? imagePath = null)
    {
        if (wm.Enabled)
        {
            var converter = new BrushConverter();
            if (string.Equals(wm.Type, "image", StringComparison.OrdinalIgnoreCase))
            {
                ConfigWatermarkText.Text = _isPersian ? "تصویر (فعال)" : "Image (Enabled)";
                WatermarkLiveBadge.Visibility = Visibility.Visible;
                WatermarkLiveBadgeText.Visibility = Visibility.Collapsed;
                WatermarkLiveBadgeImage.Visibility = Visibility.Visible;

                var imgToLoad = !string.IsNullOrWhiteSpace(imagePath) && File.Exists(imagePath)
                    ? imagePath
                    : (!string.IsNullOrWhiteSpace(_cachedWatermarkImagePath) && File.Exists(_cachedWatermarkImagePath) ? _cachedWatermarkImagePath : null);

                if (imgToLoad != null)
                {
                    try
                    {
                        var bmp = new BitmapImage();
                        bmp.BeginInit();
                        bmp.CacheOption = BitmapCacheOption.OnLoad;
                        bmp.UriSource = new Uri(imgToLoad, UriKind.Absolute);
                        bmp.EndInit();
                        bmp.Freeze();
                        WatermarkLiveBadgeImage.Source = bmp;
                    }
                    catch { }
                }
                else
                {
                    WatermarkLiveBadgeImage.Source = null;
                }

                WatermarkLiveBadge.Opacity = Math.Clamp(wm.Opacity, 0.1, 1.0);
                WatermarkLiveBadge.CornerRadius = new CornerRadius(Math.Clamp(wm.ImageRadius > 0 ? wm.ImageRadius : 4, 0, 16));
                WatermarkLiveBadge.Padding = new Thickness(4, 2, 4, 2);
                WatermarkLiveBadge.Background = (Brush)converter.ConvertFromString(_isDark ? "#162032" : "#EFF6FF")!;
                WatermarkLiveBadge.BorderBrush = (Brush)converter.ConvertFromString(_isDark ? "#2563EB" : "#BFDBFE")!;
                WatermarkLiveBadge.BorderThickness = new Thickness(1);
            }
            else
            {
                ConfigWatermarkText.Text = _isPersian ? "متن (فعال)" : "Text (Enabled)";
                WatermarkLiveBadge.Visibility = Visibility.Visible;
                WatermarkLiveBadgeImage.Visibility = Visibility.Collapsed;
                WatermarkLiveBadgeText.Visibility = Visibility.Visible;
                WatermarkLiveBadgeText.Text = string.IsNullOrWhiteSpace(wm.Text) ? "WATERMARK" : wm.Text;

                try
                {
                    if (!string.IsNullOrWhiteSpace(wm.FontColor))
                    {
                        WatermarkLiveBadgeText.Foreground = (Brush)converter.ConvertFromString(wm.FontColor)!;
                    }
                    else
                    {
                        WatermarkLiveBadgeText.Foreground = Brushes.White;
                    }

                    WatermarkLiveBadgeText.FontFamily = ResolveWatermarkFontFamily(wm.Font);

                    var scaledSize = Math.Clamp(wm.FontSize * 0.32, 9.0, 16.0);
                    WatermarkLiveBadgeText.FontSize = scaledSize;

                    if (wm.BgEnabled && !string.IsNullOrWhiteSpace(wm.BgColor))
                    {
                        var col = (Color)ColorConverter.ConvertFromString(wm.BgColor);
                        col.A = (byte)(Math.Clamp(wm.BgOpacity, 0.05, 1.0) * 255);
                        WatermarkLiveBadge.Background = new SolidColorBrush(col);
                    }
                    else
                    {
                        WatermarkLiveBadge.Background = Brushes.Transparent;
                    }

                    if (wm.BorderEnabled && !string.IsNullOrWhiteSpace(wm.BorderColor))
                    {
                        WatermarkLiveBadge.BorderBrush = (Brush)converter.ConvertFromString(wm.BorderColor)!;
                        WatermarkLiveBadge.BorderThickness = new Thickness(Math.Clamp(wm.BorderWidth, 1, 4));
                    }
                    else
                    {
                        WatermarkLiveBadge.BorderThickness = new Thickness(0);
                    }

                    WatermarkLiveBadge.CornerRadius = new CornerRadius(Math.Clamp(wm.BgRadius, 0, 16));
                    var padH = Math.Clamp(wm.BgPadding, 4, 16);
                    var padV = Math.Clamp(wm.BgPadding / 2, 2, 8);
                    WatermarkLiveBadge.Padding = new Thickness(padH, padV, padH, padV);
                    WatermarkLiveBadge.Opacity = Math.Clamp(wm.Opacity, 0.1, 1.0);
                }
                catch { }
            }
        }
        else
        {
            ConfigWatermarkText.Text = _isPersian ? "غیرفعال" : "Disabled";
            WatermarkLiveBadge.Visibility = Visibility.Collapsed;
        }
    }

    private FontFamily ResolveWatermarkFontFamily(string? fontKey)
    {
        var key = (fontKey ?? "").ToLowerInvariant();
        if (key.Contains("peyda") || string.IsNullOrWhiteSpace(key))
        {
            return ResolvePersianFont();
        }
        if (key.Contains("yekan"))
        {
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var fontsDir = Path.Combine(baseDir, "Assets", "Fonts");
                if (Directory.Exists(fontsDir))
                {
                    var folderUri = new Uri(fontsDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, UriKind.Absolute);
                    return new FontFamily(folderUri, "./#Yekan Bakh");
                }
            }
            catch { }
            return new FontFamily("Yekan Bakh, Tahoma");
        }
        if (key.Contains("nastaliq") || key.Contains("iran"))
        {
            try
            {
                var baseDir = AppDomain.CurrentDomain.BaseDirectory;
                var fontsDir = Path.Combine(baseDir, "Assets", "Fonts");
                if (Directory.Exists(fontsDir))
                {
                    var folderUri = new Uri(fontsDir.TrimEnd(Path.DirectorySeparatorChar) + Path.DirectorySeparatorChar, UriKind.Absolute);
                    return new FontFamily(folderUri, "./#IranNastaliq");
                }
            }
            catch { }
            return new FontFamily("IranNastaliq, Tahoma");
        }
        if (key.Contains("tahoma"))
        {
            return new FontFamily("Tahoma");
        }
        if (key.Contains("arial"))
        {
            return new FontFamily("Arial");
        }
        if (key.Contains("segoe"))
        {
            return new FontFamily("Segoe UI");
        }
        return ResolvePersianFont();
    }

    private async Task RunLivePipelineAsync()
    {
        if (_task == null) return;
        _cts = new CancellationTokenSource();
        var ct = _cts.Token;

        var workRoot = Path.Combine(Path.GetTempPath(), "zanburak-local", _task.PublicId);
        Directory.CreateDirectory(workRoot);
        var outDir = Path.Combine(workRoot, "out");
        Directory.CreateDirectory(outDir);

        using var client = new BackendClient(_apiHint);
        var encoder = new FfmpegEncoder(_ffmpeg);
        _encoder = encoder;

        try
        {
            // 1. Resolve local video file
            var localVideoPath = FindLocalSourceFile(_task.Raw.Filename, _task.Raw.Size);
            if (string.IsNullOrWhiteSpace(localVideoPath) || !File.Exists(localVideoPath))
            {
                SetActiveActivityLog($"Waiting for video file: {_task.Raw.Filename}...");
                localVideoPath = PromptUserForFile(_task.Raw.Filename);
                if (string.IsNullOrWhiteSpace(localVideoPath) || !File.Exists(localVideoPath))
                {
                    Fail("Raw video file was not selected.");
                    return;
                }
            }
            else
            {
                AddActivityLog(_isPersian ? $"فایل ویدیوی اصلی یافت شد: {Path.GetFileName(localVideoPath)}" : $"Local video found: {Path.GetFileName(localVideoPath)}", LogType.Success);
            }

            await LoadVideoFileAsync(localVideoPath, autoPlay: false);
            var probe = encoder.Probe(localVideoPath);

            // Stage 1: Upload Raw Video
            if (_task.RawUploaded)
            {
                SetStepStatus(1, StepState.Completed, 100);
                AddActivityLog(_isPersian ? "فایل اصلی از قبل روی هاست ذخیره‌سازی موجود است (مرحله آپلود رد شد)" : "Source video already exists on storage (upload skipped)", LogType.Success);
            }
            else
            {
                SetStepStatus(1, StepState.Running, 0);
                SetActiveActivityLog(_isPersian ? "در حال آپلود ویدیوی اصلی به سرور..." : "Uploading original raw video to server...");

                var rawUploadProgress = new Progress<(long sent, long total)>(p =>
                {
                    var pct = p.total > 0 ? Math.Clamp((double)p.sent / p.total * 100, 0, 100) : 0;
                    SetStepStatus(1, StepState.Running, pct);

                    var overall = pct * 0.3;
                    SetStatusBadge(_isPersian ? $"پردازش فعال • {FormatPercent((int)Math.Round(overall))} تکمیل شده" : $"Processing Active • {Math.Round(overall)}% Completed", true);
                    UpdateThumbProgressArc(overall);

                    if (_currentActiveLogText != null)
                    {
                        _currentActiveLogText.Text = _isPersian
                            ? $"{DateTime.Now:HH:mm} - در حال آپلود فایل اصلی ({FormatPercent((int)Math.Round(pct))})..."
                            : $"{DateTime.Now:HH:mm} - Uploading original video ({Math.Round(pct)}%)...";
                    }
                });

                var rawDuration = probe.Duration > 0 ? probe.Duration : _task.Raw.Duration;
                await client.UploadRawAsync(_task, localVideoPath, rawUploadProgress, ct, rawDuration);
                SetStepStatus(1, StepState.Completed, 100);
                AddActivityLog(_isPersian ? "آپلود ویدیوی اصلی به پایان رسید" : "Original video upload completed", LogType.Success);
            }

            // Download watermark image if needed
            string? wmImage = null;
            if (_task.Watermark.Enabled && string.Equals(_task.Watermark.Type, "image", StringComparison.OrdinalIgnoreCase) && !string.IsNullOrWhiteSpace(_task.WatermarkImageUrl))
            {
                try
                {
                    wmImage = Path.Combine(workRoot, "watermark.png");
                    if (!File.Exists(wmImage) || new FileInfo(wmImage).Length == 0)
                    {
                        await client.DownloadWatermarkAsync(_task, wmImage, ct);
                    }
                    _cachedWatermarkImagePath = wmImage;
                    SetWatermarkPreview(_task.Watermark, wmImage);
                    AddActivityLog(_isPersian ? "تصویر واترمارک با موفقیت آماده گردید" : "Watermark image ready", LogType.Success);
                }
                catch (Exception wmEx) when (wmEx is not OperationCanceledException)
                {
                    AddActivityLog(_isPersian ? $"هشدار در دانلود واترمارک ({wmEx.Message})، ادامه پردازش بدون تصویر واترمارک" : $"Warning: Watermark download failed ({wmEx.Message})", LogType.Warning);
                    wmImage = null;
                }
            }

            // Stage 2: Video Processing
            SetStepStatus(2, StepState.Running, 0);
            SetActiveActivityLog(_isPersian ? "در حال انکود و تبدیل ویدیو (۰٪)..." : "Video rendering & encoding (0%)...");
            await encoder.DetectEncoderAsync(ct);

            var lastPing = DateTime.MinValue;
            var encodeProgress = new Progress<double>(p =>
            {
                var encodePercent = Math.Clamp(p * 100, 0, 100);
                SetStepStatus(2, StepState.Running, encodePercent);

                var overall = 30 + (encodePercent * 0.5);
                SetStatusBadge(_isPersian ? $"پردازش فعال • {FormatPercent((int)Math.Round(overall))} تکمیل شده" : $"Processing Active • {Math.Round(overall)}% Completed", true);
                UpdateThumbProgressArc(overall);

                if (_currentActiveLogText != null)
                {
                    _currentActiveLogText.Text = _isPersian
                        ? $"{DateTime.Now:HH:mm} - در حال تبدیل و رندر ویدیو ({FormatPercent((int)Math.Round(encodePercent))})..."
                        : $"{DateTime.Now:HH:mm} - Video rendering & encoding ({Math.Round(encodePercent)}%)...";
                }

                if (DateTime.UtcNow - lastPing >= TimeSpan.FromSeconds(2))
                {
                    lastPing = DateTime.UtcNow;
                    _ = client.ReportProgressAsync(_task, "encoding", (int)encodePercent, 0);
                }
            });

            _renderedVideos = await encoder.EncodeAsync(localVideoPath, outDir, _task, probe, wmImage, encodeProgress, ct);
            SetStepStatus(2, StepState.Completed, 100);
            AddActivityLog(_isPersian ? "تبدیل و انکود ویدیو کامل شد" : "Video rendering & encoding completed", LogType.Success);

            // Stage 3: Bundle and Upload Outputs
            SetStepStatus(3, StepState.Running, 0);
            SetActiveActivityLog(_isPersian ? "در حال بسته‌بندی و ارسال خروجی استریم..." : "Compressing & uploading stream outputs...");

            var duration = probe.Duration > 0 ? probe.Duration : _task.Raw.Duration;
            var zip = await Task.Run(() => OutputBundler.CreateZip(outDir, _task, duration), ct);

            var bundleUploadProgress = new Progress<(long sent, long total)>(p =>
            {
                var pct = p.total > 0 ? Math.Clamp((double)p.sent / p.total * 100, 0, 100) : 0;
                SetStepStatus(3, StepState.Running, pct);

                var overall = 80 + (pct * 0.2);
                SetStatusBadge(_isPersian ? $"پردازش فعال • {FormatPercent((int)Math.Round(overall))} تکمیل شده" : $"Processing Active • {Math.Round(overall)}% Completed", true);
                UpdateThumbProgressArc(overall);
            });

            await client.UploadBundleAsync(_task, zip, bundleUploadProgress, ct, duration);
            SetStepStatus(3, StepState.Completed, 100);

            _isCompleted = true;
            SetStatusBadge(_isPersian ? "تکمیل شده • ۱۰۰٪" : "Completed • 100%", true, "#166534", "#DCFCE7", "#16A34A");
            LockStatusLabel.Text = _isPersian ? "آماده برای پخش (کلیک کنید)" : "Ready for playback (Click)";
            UpdateThumbProgressArc(100);
            StatRemaining.Text = "00:00";

            // Show mode switcher and populate quality menu
            VideoModeSwitcher.Visibility = Visibility.Visible;
            PopulateQualityMenu();

            // Show dynamic completion modal!
            ShowSuccessModal();

            // Extract thumbnail for PreviewThumbImage from rendered video
            if (_renderedVideos.Count > 0)
            {
                var sample = _renderedVideos.Values.First();
                _ = Task.Run(async () =>
                {
                    try
                    {
                        var thumbPath = Path.Combine(workRoot, "processed_thumb.jpg");
                        await encoder.ExtractFrameAsync(sample, thumbPath, 1.0);
                        if (File.Exists(thumbPath))
                        {
                            Dispatcher.Invoke(() =>
                            {
                                var bmp = new BitmapImage();
                                bmp.BeginInit();
                                bmp.CacheOption = BitmapCacheOption.OnLoad;
                                bmp.UriSource = new Uri(thumbPath, UriKind.Absolute);
                                bmp.EndInit();
                                bmp.Freeze();
                                PreviewThumbImage.Source = bmp;
                                PreviewThumbImage.Visibility = Visibility.Visible;
                                PreviewThumbPlaceholder.Visibility = Visibility.Collapsed;
                            });
                        }
                    }
                    catch { }
                });
            }

            AddActivityLog(_isPersian ? "ارسال خروجی‌های استریم و ثبت در دیتابیس کامل شد" : "Processed video upload completed", LogType.Success);
            AddActivityLog(_isPersian ? "ویدیو در سایت زنبورک فعال و آماده پخش است!" : "All outputs registered and live on server!", LogType.Success);
        }
        catch (Exception ex)
        {
            await client.FailAsync(_task, ex.Message, CancellationToken.None);
            Fail(ex.Message);
        }
        finally
        {
            _busy = false;
            _uiTimer.Stop();
            _stopwatch.Stop();
            try
            {
                if (Directory.Exists(outDir)) Directory.Delete(outDir, true);
                var zipPath = Path.Combine(workRoot, "bundle.zip");
                if (File.Exists(zipPath)) File.Delete(zipPath);
            }
            catch { }
        }
    }

    private void SetStatusBadge(string text, bool isSuccess, string? fg = null, string? bg = null, string? dotColor = null)
    {
        StatusBadgeText.Text = text;
        if (fg != null) StatusBadgeText.Foreground = (Brush)new BrushConverter().ConvertFromString(fg)!;
        if (bg != null) StatusBadge.Background = (Brush)new BrushConverter().ConvertFromString(bg)!;
        if (dotColor != null) StatusDot.Fill = (Brush)new BrushConverter().ConvertFromString(dotColor)!;
    }

    private void AddActivityLog(string message, LogType type, string? timestamp = null)
    {
        timestamp ??= DateTime.Now.ToString("HH:mm");
        if (_isPersian) timestamp = ToPersianDigits(timestamp);

        var grid = new Grid { Margin = new Thickness(0, 3, 0, 3) };
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(16) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dotColor = type switch
        {
            LogType.Success => "#10B981",
            LogType.Warning => "#F59E0B",
            LogType.Error => "#EF4444",
            _ => "#3B82F6",
        };

        var dot = new Ellipse
        {
            Width = 6,
            Height = 6,
            Fill = (Brush)new BrushConverter().ConvertFromString(dotColor)!,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            Margin = new Thickness(2, 0, 0, 0),
            FlowDirection = FlowDirection.LeftToRight
        };

        var text = new TextBlock
        {
            Text = $"{timestamp} - {message}",
            FontSize = 11.5,
            Foreground = (Brush)new BrushConverter().ConvertFromString(_isDark ? "#E2E8F0" : "#334155")!,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        Grid.SetColumn(dot, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(dot);
        grid.Children.Add(text);

        if (_currentActiveLogPill != null && ActivityLogContainer.Children.Contains(_currentActiveLogPill))
        {
            var idx = ActivityLogContainer.Children.IndexOf(_currentActiveLogPill);
            ActivityLogContainer.Children.Insert(idx, grid);
        }
        else
        {
            ActivityLogContainer.Children.Add(grid);
        }
        ActivityLogScrollViewer?.ScrollToEnd();
    }

    private void SetActiveActivityLog(string message, string? timestamp = null)
    {
        timestamp ??= DateTime.Now.ToString("HH:mm");
        if (_isPersian) timestamp = ToPersianDigits(timestamp);

        if (_currentActiveLogPill != null && ActivityLogContainer.Children.Contains(_currentActiveLogPill))
        {
            ActivityLogContainer.Children.Remove(_currentActiveLogPill);
        }

        var pill = new Border
        {
            Background = (Brush)new BrushConverter().ConvertFromString(_isDark ? "#1E3A8A" : "#EFF6FF")!,
            BorderBrush = (Brush)new BrushConverter().ConvertFromString(_isDark ? "#3B82F6" : "#DBEAFE")!,
            BorderThickness = new Thickness(1),
            CornerRadius = new CornerRadius(6),
            Padding = new Thickness(8, 5, 8, 5),
            Margin = new Thickness(0, 4, 0, 0),
        };

        var grid = new Grid();
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(18) });
        grid.ColumnDefinitions.Add(new ColumnDefinition { Width = new GridLength(1, GridUnitType.Star) });

        var dot = new Ellipse
        {
            Width = 7,
            Height = 7,
            Fill = (Brush)new BrushConverter().ConvertFromString("#2563EB")!,
            VerticalAlignment = VerticalAlignment.Center,
            HorizontalAlignment = HorizontalAlignment.Left,
            FlowDirection = FlowDirection.LeftToRight
        };

        var text = new TextBlock
        {
            Text = $"{timestamp} - {message}",
            FontSize = 11.5,
            FontWeight = FontWeights.Medium,
            Foreground = (Brush)new BrushConverter().ConvertFromString(_isDark ? "#BFDBFE" : "#1D4ED8")!,
            VerticalAlignment = VerticalAlignment.Center,
            TextWrapping = TextWrapping.Wrap,
        };

        Grid.SetColumn(dot, 0);
        Grid.SetColumn(text, 1);
        grid.Children.Add(dot);
        grid.Children.Add(text);
        pill.Child = grid;

        _currentActiveLogPill = pill;
        _currentActiveLogText = text;
        ActivityLogContainer.Children.Add(pill);
        ActivityLogScrollViewer?.ScrollToEnd();
    }

    // ==================== PROCESSED OUTPUT PLAYBACK & QUALITY SELECTOR ====================

    private void OnTabBtnRawClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SwitchToRawVideo();
    }

    private void OnTabBtnProcessedClicked(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SwitchToProcessedVideo();
    }

    private void OnToggleQualityMenu(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        QualityPopup.IsOpen = !QualityPopup.IsOpen;
    }

    private void OnToggleSpeedMenu(object sender, MouseButtonEventArgs e)
    {
        e.Handled = true;
        SpeedPopup.IsOpen = !SpeedPopup.IsOpen;
    }

    private void OnOutputPreviewCardClicked(object sender, MouseButtonEventArgs e)
    {
        if (_isCompleted && _renderedVideos.Count > 0)
        {
            SwitchToProcessedVideo();
        }
    }

    private void SwitchToProcessedVideo()
    {
        if (_renderedVideos.Count == 0) return;
        _activeVideoMode = VideoPlaybackMode.Processed;

        TabBtnRaw.Background = Brushes.Transparent;
        TabTxtRaw.Foreground = (Brush)new BrushConverter().ConvertFromString("#94A3B8")!;
        TabIconRaw.Fill = (Brush)new BrushConverter().ConvertFromString("#64748B")!;

        TabBtnProcessed.Background = (Brush)new BrushConverter().ConvertFromString("#10B981")!;
        TabTxtProcessed.Foreground = Brushes.White;
        TabIconProcessed.Fill = Brushes.White;

        QualityContainer.Visibility = Visibility.Visible;

        if (_currentRenderedQuality == 0 || !_renderedVideos.ContainsKey(_currentRenderedQuality))
        {
            _currentRenderedQuality = _renderedVideos.Keys.OrderByDescending(k => k).First();
        }
        QualityButtonText.Text = $"{_currentRenderedQuality}p";
        PopulateQualityMenu();

        var path = _renderedVideos[_currentRenderedQuality];
        _currentVideoPath = path;

        var currentPos = PlayerMediaElement.Position;
        var wasPlaying = _isPlaying;
        PlayerMediaElement.Source = new Uri(path, UriKind.Absolute);
        PlayerMediaElement.Position = currentPos;
        VideoPreviewImage.Visibility = Visibility.Collapsed;
        if (wasPlaying)
        {
            PlayerMediaElement.Play();
            _isPlaying = true;
            PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 3 0 L 3 12 L 0 12 Z M 6 0 L 9 0 L 9 12 L 6 12 Z");
        }
        AddActivityLog(_isPersian ? $"نمایش خروجی پردازش‌شده ({_currentRenderedQuality}p)" : $"Viewing processed video ({_currentRenderedQuality}p)", LogType.Info);
    }

    private void SwitchToRawVideo()
    {
        if (string.IsNullOrWhiteSpace(_rawVideoPath) || !File.Exists(_rawVideoPath)) return;
        _activeVideoMode = VideoPlaybackMode.Raw;

        TabBtnRaw.Background = (Brush)new BrushConverter().ConvertFromString("#2563EB")!;
        TabTxtRaw.Foreground = Brushes.White;
        TabIconRaw.Fill = Brushes.White;

        TabBtnProcessed.Background = Brushes.Transparent;
        TabTxtProcessed.Foreground = (Brush)new BrushConverter().ConvertFromString("#94A3B8")!;
        TabIconProcessed.Fill = (Brush)new BrushConverter().ConvertFromString("#10B981")!;

        QualityContainer.Visibility = Visibility.Collapsed;

        _currentVideoPath = _rawVideoPath;

        var currentPos = PlayerMediaElement.Position;
        var wasPlaying = _isPlaying;
        PlayerMediaElement.Source = new Uri(_rawVideoPath, UriKind.Absolute);
        PlayerMediaElement.Position = currentPos;
        VideoPreviewImage.Visibility = Visibility.Collapsed;
        if (wasPlaying)
        {
            PlayerMediaElement.Play();
            _isPlaying = true;
            PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 3 0 L 3 12 L 0 12 Z M 6 0 L 9 0 L 9 12 L 6 12 Z");
        }
        AddActivityLog(_isPersian ? "نمایش ویدیوی خام اصلی" : "Viewing raw original video", LogType.Info);
    }

    private void SwitchProcessedQuality(int q)
    {
        if (!_renderedVideos.TryGetValue(q, out var path) || !File.Exists(path)) return;
        _currentRenderedQuality = q;
        QualityButtonText.Text = $"{q}p";
        PopulateQualityMenu();

        _currentVideoPath = path;

        var currentPos = PlayerMediaElement.Position;
        var wasPlaying = _isPlaying;
        PlayerMediaElement.Source = new Uri(path, UriKind.Absolute);
        PlayerMediaElement.Position = currentPos;
        VideoPreviewImage.Visibility = Visibility.Collapsed;
        if (wasPlaying)
        {
            PlayerMediaElement.Play();
            _isPlaying = true;
            PlayPauseIcon.Data = Geometry.Parse("M 0 0 L 3 0 L 3 12 L 0 12 Z M 6 0 L 9 0 L 9 12 L 6 12 Z");
        }
        AddActivityLog(_isPersian ? $"کیفیت پخش به {q}p تغییر یافت" : $"Playback quality switched to {q}p", LogType.Info);
    }

    private void PopulateQualityMenu()
    {
        QualityOptionsContainer.Children.Clear();
        foreach (var kvp in _renderedVideos.OrderByDescending(k => k.Key))
        {
            var q = kvp.Key;
            var isCurrent = (q == _currentRenderedQuality);

            var itemBorder = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = isCurrent ? (Brush)new BrushConverter().ConvertFromString("#2563EB")! : Brushes.Transparent,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                Tag = q,
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (isCurrent)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = "✓ ",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 0, 4, 0),
                });
            }
            sp.Children.Add(new TextBlock
            {
                Text = $"{q}p",
                FontSize = 11,
                FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Medium,
                Foreground = isCurrent ? Brushes.White : (Brush)new BrushConverter().ConvertFromString("#E2E8F0")!,
            });
            itemBorder.Child = sp;

            itemBorder.MouseEnter += (s, e) =>
            {
                if ((int)itemBorder.Tag != _currentRenderedQuality)
                    itemBorder.Background = (Brush)new BrushConverter().ConvertFromString("#1E293B")!;
            };
            itemBorder.MouseLeave += (s, e) =>
            {
                if ((int)itemBorder.Tag != _currentRenderedQuality)
                    itemBorder.Background = Brushes.Transparent;
            };
            itemBorder.PreviewMouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                QualityPopup.IsOpen = false;
                SwitchProcessedQuality((int)itemBorder.Tag);
            };

            QualityOptionsContainer.Children.Add(itemBorder);
        }
    }

    private void PopulateSpeedMenu()
    {
        if (SpeedOptionsContainer == null) return;
        SpeedOptionsContainer.Children.Clear();
        var speeds = new double[] { 0.5, 0.75, 1.0, 1.25, 1.5, 2.0 };
        foreach (var speed in speeds)
        {
            var isCurrent = Math.Abs(speed - _currentSpeedRatio) < 0.01;
            var itemBorder = new Border
            {
                CornerRadius = new CornerRadius(5),
                Background = isCurrent ? (Brush)new BrushConverter().ConvertFromString("#2563EB")! : Brushes.Transparent,
                Padding = new Thickness(10, 5, 10, 5),
                Margin = new Thickness(0, 1, 0, 1),
                Cursor = Cursors.Hand,
                Tag = speed,
            };
            var sp = new StackPanel { Orientation = Orientation.Horizontal };
            if (isCurrent)
            {
                sp.Children.Add(new TextBlock
                {
                    Text = "✓ ",
                    FontSize = 11,
                    FontWeight = FontWeights.Bold,
                    Foreground = Brushes.White,
                    Margin = new Thickness(0, 0, 4, 0),
                });
            }
            sp.Children.Add(new TextBlock
            {
                Text = $"{speed:0.##}x" + (Math.Abs(speed - 1.0) < 0.01 ? (_isPersian ? " (عادی)" : " (Normal)") : ""),
                FontSize = 11,
                FontWeight = isCurrent ? FontWeights.Bold : FontWeights.Medium,
                Foreground = isCurrent ? Brushes.White : (Brush)new BrushConverter().ConvertFromString("#E2E8F0")!,
            });
            itemBorder.Child = sp;

            itemBorder.MouseEnter += (s, e) =>
            {
                if (Math.Abs((double)itemBorder.Tag - _currentSpeedRatio) >= 0.01)
                    itemBorder.Background = (Brush)new BrushConverter().ConvertFromString("#1E293B")!;
            };
            itemBorder.MouseLeave += (s, e) =>
            {
                if (Math.Abs((double)itemBorder.Tag - _currentSpeedRatio) >= 0.01)
                    itemBorder.Background = Brushes.Transparent;
            };
            itemBorder.PreviewMouseLeftButtonUp += (s, e) =>
            {
                e.Handled = true;
                SpeedPopup.IsOpen = false;
                SetPlaybackSpeed((double)itemBorder.Tag);
            };

            SpeedOptionsContainer.Children.Add(itemBorder);
        }
    }

    private void SetPlaybackSpeed(double speed)
    {
        _currentSpeedRatio = speed;
        try
        {
            PlayerMediaElement.SpeedRatio = speed;
        }
        catch { }
        if (SpeedButtonText != null)
        {
            SpeedButtonText.Text = $"{speed:0.##}x";
        }
        PopulateSpeedMenu();
    }

    private void Fail(string message)
    {
        HideLoadingModal();
        _busy = false;
        _uiTimer.Stop();
        _stopwatch.Stop();
        SetStatusBadge(_isPersian ? "خطا در پردازش" : "Processing Error", false, "#991B1B", "#FEE2E2", "#DC2626");
        AddActivityLog($"Error: {message}", LogType.Error);
    }

    private string? PromptUserForFile(string expectedName)
    {
        var lastDir = LoadLastDirectory();
        var initial = !string.IsNullOrWhiteSpace(lastDir) && Directory.Exists(lastDir)
            ? lastDir
            : Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads");
        if (!Directory.Exists(initial))
        {
            initial = Environment.GetFolderPath(Environment.SpecialFolder.MyVideos);
        }

        var ofd = new Microsoft.Win32.OpenFileDialog
        {
            Title = _isPersian ? $"انتخاب فایل ویدیوی خام: {expectedName}" : $"Select raw video: {expectedName}",
            Filter = "Video Files (*.mp4;*.mov;*.mkv;*.webm;*.avi;*.ts)|*.mp4;*.mov;*.mkv;*.webm;*.avi;*.ts|All Files (*.*)|*.*",
            FileName = expectedName,
            InitialDirectory = initial,
            RestoreDirectory = true,
        };

        if (ofd.ShowDialog(this) == true)
        {
            SaveLastDirectory(Path.GetDirectoryName(ofd.FileName));
            return ofd.FileName;
        }
        return null;
    }

    private static string? TryResolveShortcut(string lnkPath)
    {
        try
        {
            var shellType = Type.GetTypeFromProgID("WScript.Shell");
            if (shellType == null) return null;
            dynamic shell = Activator.CreateInstance(shellType)!;
            dynamic shortcut = shell.CreateShortcut(lnkPath);
            string targetPath = (string)shortcut.TargetPath;
            if (!string.IsNullOrWhiteSpace(targetPath) && File.Exists(targetPath))
            {
                return targetPath;
            }
        }
        catch { }
        return null;
    }

    private static string? FindLocalSourceFile(string filename, long expectedSize = 0)
    {
        if (string.IsNullOrWhiteSpace(filename)) return null;

        // 1. Check last directory and its subdirectories
        var lastDir = LoadLastDirectory();
        if (!string.IsNullOrWhiteSpace(lastDir) && Directory.Exists(lastDir))
        {
            var p = Path.Combine(lastDir, filename);
            if (File.Exists(p)) return p;

            try
            {
                var match = Directory.GetFiles(lastDir, "*.*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), filename, StringComparison.OrdinalIgnoreCase));
                if (match != null) return match;

                foreach (var sub in Directory.GetDirectories(lastDir))
                {
                    var subFile = Path.Combine(sub, filename);
                    if (File.Exists(subFile)) return subFile;

                    var subMatch = Directory.GetFiles(sub, "*.*", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault(f => string.Equals(Path.GetFileName(f), filename, StringComparison.OrdinalIgnoreCase));
                    if (subMatch != null) return subMatch;
                }
            }
            catch { }
        }

        // 2. Check Windows Recent shortcuts (browser file dialog adds chosen file here)
        try
        {
            var appData = Environment.GetFolderPath(Environment.SpecialFolder.ApplicationData);
            var recentDir = Path.Combine(appData, "Microsoft", "Windows", "Recent");
            if (Directory.Exists(recentDir))
            {
                var directLnk = Path.Combine(recentDir, filename + ".lnk");
                if (File.Exists(directLnk))
                {
                    var resolved = TryResolveShortcut(directLnk);
                    if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                    {
                        SaveLastDirectory(Path.GetDirectoryName(resolved));
                        return resolved;
                    }
                }

                var recentLnks = new DirectoryInfo(recentDir)
                    .GetFiles("*.lnk")
                    .OrderByDescending(f => f.LastWriteTimeUtc)
                    .Take(40);

                foreach (var lnk in recentLnks)
                {
                    var resolved = TryResolveShortcut(lnk.FullName);
                    if (!string.IsNullOrWhiteSpace(resolved) && File.Exists(resolved))
                    {
                        if (string.Equals(Path.GetFileName(resolved), filename, StringComparison.OrdinalIgnoreCase))
                        {
                            SaveLastDirectory(Path.GetDirectoryName(resolved));
                            return resolved;
                        }
                    }
                }
            }
        }
        catch { }

        // 3. Search common user directories
        var candidates = new List<string>
        {
            Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.UserProfile), "Downloads"),
            Environment.GetFolderPath(Environment.SpecialFolder.MyVideos),
            Environment.GetFolderPath(Environment.SpecialFolder.Desktop),
            Environment.GetFolderPath(Environment.SpecialFolder.MyDocuments),
            @"c:\zanburak",
        };

        foreach (var dir in candidates)
        {
            if (string.IsNullOrWhiteSpace(dir) || !Directory.Exists(dir)) continue;

            var direct = Path.Combine(dir, filename);
            if (File.Exists(direct))
            {
                SaveLastDirectory(dir);
                return direct;
            }

            try
            {
                var match = Directory.GetFiles(dir, "*.*", SearchOption.TopDirectoryOnly)
                    .FirstOrDefault(f => string.Equals(Path.GetFileName(f), filename, StringComparison.OrdinalIgnoreCase));
                if (match != null)
                {
                    SaveLastDirectory(dir);
                    return match;
                }

                // Check 1 level of subdirectories
                foreach (var sub in Directory.GetDirectories(dir))
                {
                    var sp = Path.Combine(sub, filename);
                    if (File.Exists(sp))
                    {
                        SaveLastDirectory(sub);
                        return sp;
                    }

                    var subMatch = Directory.GetFiles(sub, "*.*", SearchOption.TopDirectoryOnly)
                        .FirstOrDefault(f => string.Equals(Path.GetFileName(f), filename, StringComparison.OrdinalIgnoreCase));
                    if (subMatch != null)
                    {
                        SaveLastDirectory(sub);
                        return subMatch;
                    }
                }
            }
            catch { }
        }

        return null;
    }

    private static string? LoadLastDirectory()
    {
        try
        {
            var p = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zanburak", "last-dir.txt");
            return File.Exists(p) ? File.ReadAllText(p).Trim() : null;
        }
        catch { return null; }
    }

    private static void SaveLastDirectory(string? dir)
    {
        if (string.IsNullOrWhiteSpace(dir)) return;
        try
        {
            var folder = Path.Combine(Environment.GetFolderPath(Environment.SpecialFolder.LocalApplicationData), "Zanburak");
            Directory.CreateDirectory(folder);
            File.WriteAllText(Path.Combine(folder, "last-dir.txt"), dir);
        }
        catch { }
    }

    private static string FormatDuration(int seconds)
    {
        if (seconds <= 0) return "00:00";
        var ts = TimeSpan.FromSeconds(seconds);
        return ts.Hours > 0
            ? $"{ts.Hours:00}:{ts.Minutes:00}:{ts.Seconds:00}"
            : $"{ts.Minutes:00}:{ts.Seconds:00}";
    }

    private static string FormatBytes(long bytes)
    {
        if (bytes <= 0) return "--";
        string[] units = { "B", "KB", "MB", "GB", "TB" };
        double v = bytes;
        int i = 0;
        while (v >= 1024 && i < units.Length - 1)
        {
            v /= 1024;
            i++;
        }
        return $"{v:0.#} {units[i]}";
    }

    private string FormatPercent(int percent)
    {
        return _isPersian ? $"{ToPersianDigits(percent.ToString())}٪" : $"{percent}%";
    }

    private static string ToPersianDigits(string input)
    {
        if (string.IsNullOrEmpty(input)) return input;
        return input
            .Replace('0', '۰')
            .Replace('1', '۱')
            .Replace('2', '۲')
            .Replace('3', '۳')
            .Replace('4', '۴')
            .Replace('5', '۵')
            .Replace('6', '۶')
            .Replace('7', '۷')
            .Replace('8', '۸')
            .Replace('9', '۹');
    }

    protected override void OnClosing(System.ComponentModel.CancelEventArgs e)
    {
        if (_busy && _task != null)
        {
            try
            {
                _cts?.Cancel();
                using var client = new BackendClient(_apiHint);
                Task.Run(async () =>
                {
                    try
                    {
                        await client.FailAsync(_task, _isPersian
                            ? "پردازش توسط کاربر لغو شد (بسته شدن نرم‌افزار)."
                            : "Processing cancelled by user (application closed).");
                    }
                    catch { }
                }).Wait(2500);
            }
            catch { }
        }

        base.OnClosing(e);
    }

    private enum LogType
    {
        Success,
        Info,
        Warning,
        Error
    }
}
