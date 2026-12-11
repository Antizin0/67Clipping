using System;
using System.IO;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Shapes;

namespace SixSevenClipping.Controls;

public partial class TimelineTrimmer : System.Windows.Controls.UserControl
{
    private const double HandleWidth = 12;
    private const double MinClipGapSeconds = 0.2;

    private enum DragMode
    {
        None,
        Scrub,
        LeftHandle,
        RightHandle,
    }

    private DragMode _dragMode = DragMode.None;
    private double _durationSeconds = 10;
    private double _trimStartSeconds;
    private double _trimEndSeconds = 10;
    private double _playheadSeconds;
    private long _lastPreviewTickMs;

    public event Action? DragStarted;
    public event Action<double>? SeekRequested;
    public event Action<double>? DragCompleted;
    public event Action<double, double>? TrimRangeChanged;

    public double DurationSeconds => _durationSeconds;
    public double TrimStartSeconds => _trimStartSeconds;
    public double TrimEndSeconds => _trimEndSeconds;

    public TimelineTrimmer()
    {
        InitializeComponent();
    }

    public void Configure(double durationSeconds)
    {
        _durationSeconds = Math.Max(0.2, durationSeconds);
        _trimStartSeconds = 0;
        _trimEndSeconds = _durationSeconds;
        _playheadSeconds = 0;
        FilmstripImage.Source = null;

        DrawRuler();
        UpdateVisuals();
        TrimRangeChanged?.Invoke(_trimStartSeconds, _trimEndSeconds);
    }

    public void SetDurationKeepHandlesIfValid(double durationSeconds)
    {
        double nextDur = Math.Max(0.2, durationSeconds);
        bool wasFull = Math.Abs(_trimEndSeconds - _durationSeconds) < 0.15;
        _durationSeconds = nextDur;
        if (wasFull || _trimEndSeconds > _durationSeconds)
        {
            _trimEndSeconds = _durationSeconds;
        }
        if (_trimStartSeconds > _trimEndSeconds - MinClipGapSeconds)
        {
            _trimStartSeconds = Math.Max(0, _trimEndSeconds - MinClipGapSeconds);
        }
        DrawRuler();
        UpdateVisuals();
        TrimRangeChanged?.Invoke(_trimStartSeconds, _trimEndSeconds);
    }

    public void ResetTrim()
    {
        _trimStartSeconds = 0;
        _trimEndSeconds = _durationSeconds;
        UpdateVisuals();
        TrimRangeChanged?.Invoke(_trimStartSeconds, _trimEndSeconds);
    }

    public void SetPlayhead(double seconds)
    {
        if (_dragMode == DragMode.Scrub) return;
        _playheadSeconds = Math.Clamp(seconds, 0, _durationSeconds);
        UpdatePlayheadVisual();
    }

    public void SetFilmstrip(string? imagePath)
    {
        if (string.IsNullOrWhiteSpace(imagePath) || !File.Exists(imagePath))
        {
            FilmstripImage.Source = null;
            return;
        }

        try
        {
            var bmp = new BitmapImage();
            bmp.BeginInit();
            bmp.CacheOption = BitmapCacheOption.OnLoad;
            bmp.UriSource = new Uri(imagePath, UriKind.Absolute);
            bmp.EndInit();
            bmp.Freeze();
            FilmstripImage.Source = bmp;
        }
        catch
        {
            FilmstripImage.Source = null;
        }
    }

    private double UsableWidth => Math.Max(40, TrackGrid.ActualWidth - (HandleWidth * 2));

    private double SecondsToX(double sec)
    {
        double ratio = _durationSeconds > 0 ? Math.Clamp(sec / _durationSeconds, 0, 1) : 0;
        return HandleWidth + (ratio * UsableWidth);
    }

    private double XToSeconds(double x)
    {
        double ratio = Math.Clamp((x - HandleWidth) / UsableWidth, 0, 1);
        return ratio * _durationSeconds;
    }

    private void TrackGrid_SizeChanged(object sender, SizeChangedEventArgs e)
    {
        DrawRuler();
        UpdateVisuals();
    }

    private void DrawRuler()
    {
        RulerCanvas.Children.Clear();
        double width = TrackGrid.ActualWidth;
        if (width <= 40 || _durationSeconds <= 0) return;

        int majorCount = Math.Clamp((int)(width / 80), 4, 12);
        double rawStep = _durationSeconds / majorCount;
        double[] niceSteps = { 0.5, 1, 2, 5, 10, 15, 30, 60, 120 };
        double majorStep = niceSteps[^1];
        foreach (double s in niceSteps)
        {
            if (s >= rawStep)
            {
                majorStep = s;
                break;
            }
        }
        double minorStep = majorStep / 4.0;

        var tickBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(110, 110, 122));
        var majorBrush = new SolidColorBrush(System.Windows.Media.Color.FromRgb(175, 175, 188));

        for (double t = 0; t <= _durationSeconds + 0.001; t += minorStep)
        {
            double x = SecondsToX(Math.Min(t, _durationSeconds));
            bool isMajor = Math.Abs((t / majorStep) - Math.Round(t / majorStep)) < 0.01;

            var tick = new Line
            {
                X1 = x,
                X2 = x,
                Y1 = isMajor ? 14 : 18,
                Y2 = 23,
                Stroke = isMajor ? majorBrush : tickBrush,
                StrokeThickness = 1,
            };
            RulerCanvas.Children.Add(tick);

            if (isMajor && x < width - 28)
            {
                int totalSec = (int)Math.Round(t);
                string labelText = $"{totalSec / 60}:{totalSec % 60:D2}";
                var label = new TextBlock
                {
                    Text = labelText,
                    FontSize = 10,
                    Foreground = majorBrush,
                };
                Canvas.SetLeft(label, x + 3);
                Canvas.SetTop(label, 2);
                RulerCanvas.Children.Add(label);
            }
        }
    }

    private void UpdateVisuals()
    {
        double width = TrackGrid.ActualWidth;
        if (width <= 40) return;

        double leftX = SecondsToX(_trimStartSeconds);
        double rightX = SecondsToX(_trimEndSeconds);

        Canvas.SetLeft(LeftHandle, leftX - HandleWidth);
        Canvas.SetLeft(RightHandle, rightX);

        LeftMask.Width = Math.Max(0, leftX - HandleWidth);

        double rightMaskLeft = rightX + HandleWidth;
        Canvas.SetLeft(RightMask, rightMaskLeft);
        RightMask.Width = Math.Max(0, width - rightMaskLeft);

        double selWidth = Math.Max(0, rightX - leftX);
        Canvas.SetLeft(TopSelectionBorder, leftX);
        TopSelectionBorder.Width = selWidth;
        Canvas.SetLeft(BottomSelectionBorder, leftX);
        BottomSelectionBorder.Width = selWidth;

        UpdatePlayheadVisual();
    }

    private void UpdatePlayheadVisual()
    {
        if (TrackGrid.ActualWidth <= 40) return;
        double x = SecondsToX(_playheadSeconds);
        Canvas.SetLeft(PlayheadArrow, x);
        Canvas.SetLeft(PlayheadLine, x - 1);
    }

    private void Track_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        if (sender is not IInputElement el) return;
        _dragMode = DragMode.Scrub;
        _lastPreviewTickMs = 0;
        el.CaptureMouse();
        DragStarted?.Invoke();
        ScrubToPoint(e.GetPosition(TrackGrid).X, forceSeek: true);
        e.Handled = true;
    }

    private void Ruler_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragMode != DragMode.Scrub) return;
        ScrubToPoint(e.GetPosition(TrackGrid).X, forceSeek: false);
    }

    private void Ruler_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        if (_dragMode != DragMode.Scrub) return;
        double sec = XToSeconds(e.GetPosition(TrackGrid).X);
        _playheadSeconds = sec;
        UpdatePlayheadVisual();
        _dragMode = DragMode.None;
        if (sender is IInputElement el) el.ReleaseMouseCapture();
        DragCompleted?.Invoke(sec);
    }

    private void ScrubToPoint(double x, bool forceSeek)
    {
        double sec = XToSeconds(x);
        _playheadSeconds = sec;
        UpdatePlayheadVisual();
        EmitThrottledSeek(sec, forceSeek);
    }

    private void LeftHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragMode = DragMode.LeftHandle;
        _lastPreviewTickMs = 0;
        LeftHandle.CaptureMouse();
        DragStarted?.Invoke();
        e.Handled = true;
    }

    private void RightHandle_MouseLeftButtonDown(object sender, MouseButtonEventArgs e)
    {
        _dragMode = DragMode.RightHandle;
        _lastPreviewTickMs = 0;
        RightHandle.CaptureMouse();
        DragStarted?.Invoke();
        e.Handled = true;
    }

    private void Handle_MouseMove(object sender, System.Windows.Input.MouseEventArgs e)
    {
        if (_dragMode != DragMode.LeftHandle && _dragMode != DragMode.RightHandle) return;

        double x = e.GetPosition(TrackGrid).X;
        double sec = XToSeconds(x);

        if (_dragMode == DragMode.LeftHandle)
        {
            _trimStartSeconds = Math.Clamp(sec, 0, Math.Max(0, _trimEndSeconds - MinClipGapSeconds));
            _playheadSeconds = _trimStartSeconds;
            UpdateVisuals();
            EmitThrottledSeek(_trimStartSeconds, forceSeek: false);
            TrimRangeChanged?.Invoke(_trimStartSeconds, _trimEndSeconds);
        }
        else if (_dragMode == DragMode.RightHandle)
        {
            _trimEndSeconds = Math.Clamp(sec, Math.Min(_durationSeconds, _trimStartSeconds + MinClipGapSeconds), _durationSeconds);
            _playheadSeconds = _trimEndSeconds;
            UpdateVisuals();
            EmitThrottledSeek(_trimEndSeconds, forceSeek: false);
            TrimRangeChanged?.Invoke(_trimStartSeconds, _trimEndSeconds);
        }
    }

    private void Handle_MouseLeftButtonUp(object sender, MouseButtonEventArgs e)
    {
        var finishedMode = _dragMode;
        _dragMode = DragMode.None;
        if (finishedMode == DragMode.LeftHandle) LeftHandle.ReleaseMouseCapture();
        else if (finishedMode == DragMode.RightHandle) RightHandle.ReleaseMouseCapture();

        double targetSec = finishedMode == DragMode.LeftHandle ? _trimStartSeconds : _trimEndSeconds;
        DragCompleted?.Invoke(targetSec);
    }

    private void EmitThrottledSeek(double sec, bool forceSeek)
    {
        long now = Environment.TickCount64;
        if (forceSeek || now - _lastPreviewTickMs >= 80)
        {
            _lastPreviewTickMs = now;
            SeekRequested?.Invoke(sec);
        }
    }
}
