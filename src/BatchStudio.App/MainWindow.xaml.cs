using System.ComponentModel;
using System.Globalization;
using System.Windows;
using System.Windows.Input;
using System.Windows.Controls;
using System.Windows.Media;
using System.Windows.Media.Imaging;
using System.Windows.Threading;
using BatchStudio.App.Services;
using BatchStudio.App.ViewModels;

namespace BatchStudio.App;

public partial class MainWindow : Window
{
    public MainWindow()
    {
        InitializeComponent();
        // On small screens (laptops, 1366x768…) open maximized instead of overflowing the screen.
        var area = SystemParameters.WorkArea;
        if (area.Width < Width + 40 || area.Height < Height + 40)
        {
            Width = Math.Min(Width, area.Width);
            Height = Math.Min(Height, area.Height);
            WindowState = WindowState.Maximized;
        }
        // Esc closes the supplier / client details
        // mouse side buttons: back / forward between pages (like a browser)
        PreviewMouseUp += (_, e) =>
        {
            if (DataContext is not MainViewModel vm || vm.IsLocked) return;
            if (e.ChangedButton == System.Windows.Input.MouseButton.XButton1) { vm.GoBack(); e.Handled = true; }
            else if (e.ChangedButton == System.Windows.Input.MouseButton.XButton2) { vm.GoForward(); e.Handled = true; }
        };
        PreviewKeyDown += (_, e) =>
        {
            if (DataContext is MainViewModel { IsLocked: true }) return;
            if (e.Key == System.Windows.Input.Key.Escape && DataContext is MainViewModel { IsPartyDetailsOpen: true } vm)
            {
                vm.PartyDetails.CancelCommand.Execute(null);
                e.Handled = true;
            }
        };
    }

    // ---------------------------------------------------------------- logo menu and Secure mode lock screen
    private void OnLockMouseMove(object sender, MouseEventArgs e) => LockParticles.SetPointer(e.GetPosition(LockParticles));
    private void OnLockMouseLeave(object sender, MouseEventArgs e) => LockParticles.SetPointer(null);

    private readonly DispatcherTimer _clock = new() { Interval = TimeSpan.FromSeconds(1) };

    private void OnLockVisibleChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        if (LockScreen.IsVisible)
        {
            LockPassword.Clear();
            Tick(null, EventArgs.Empty);
            _clock.Tick -= Tick;
            _clock.Tick += Tick;
            _clock.Start();
            Dispatcher.BeginInvoke(() => { LockPassword.Focus(); Keyboard.Focus(LockPassword); }, DispatcherPriority.Input);
        }
        else _clock.Stop();
    }

    private void Tick(object? sender, EventArgs e)
    {
        var now = DateTime.Now;
        var culture = LanguageService.CurrentFlow == FlowDirection.RightToLeft ? new CultureInfo("ar-EG") : new CultureInfo("en-US");
        ClockText.Text = now.ToString("HH:mm", CultureInfo.InvariantCulture);
        SecondsText.Text = now.ToString("ss", CultureInfo.InvariantCulture);
        DateText.Text = now.ToString("dddd, d MMMM yyyy", culture);
    }

    private void OnLockUnlock(object sender, RoutedEventArgs e) => TryUnlockScreen();

    private void TryUnlockScreen()
    {
        if (DataContext is not MainViewModel vm) return;
        if (!vm.TryUnlockScreen(LockPassword.Password))
        {
            LockPassword.Clear();
            LockPassword.Focus();
            // a little shake on a wrong password
            var t = new TranslateTransform();
            LockPassword.RenderTransform = t;
            var a = new System.Windows.Media.Animation.DoubleAnimationUsingKeyFrames { Duration = TimeSpan.FromMilliseconds(360) };
            foreach (var (ms, x) in new[] { (0, 0.0), (60, -10.0), (120, 9.0), (180, -6.0), (240, 4.0), (360, 0.0) })
                a.KeyFrames.Add(new System.Windows.Media.Animation.LinearDoubleKeyFrame(x, System.Windows.Media.Animation.KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(ms))));
            t.BeginAnimation(TranslateTransform.XProperty, a);
        }
        else LockPassword.Clear();
    }

    private void OnLockKeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Enter) { e.Handled = true; TryUnlockScreen(); }
    }

    private int _lockTyped;

    /// <summary>Opens as soon as the typed password is right (like a Windows PIN); a wrong one is only reported on Enter.</summary>
    private async void OnLockPasswordChanged(object sender, RoutedEventArgs e)
    {
        LockHint.Visibility = LockPassword.Password.Length == 0 ? Visibility.Visible : Visibility.Collapsed;
        if (DataContext is not MainViewModel vm || !vm.IsLocked) return;
        if (vm.LockError.Length > 0) vm.LockError = "";
        var pw = LockPassword.Password;
        int n = ++_lockTyped;
        if (pw.Length < BatchStudio.Core.Security.PasswordHash.MinLength) return;
        bool ok = await Task.Run(() => vm.CheckScreenPassword(pw));
        if (ok && n == _lockTyped && vm.IsLocked) { vm.TryUnlockScreen(pw); LockPassword.Clear(); }
    }

    private async void OnLockForgot(object sender, MouseButtonEventArgs e)
    {
        if (DataContext is MainViewModel vm) await vm.ForgotScreenPasswordAsync();
    }

    protected override void OnClosing(CancelEventArgs e)
    {
        if (DataContext is MainViewModel vm && !vm.OnClosing()) e.Cancel = true;
        base.OnClosing(e);
    }

    // ------------------------------------------------------------------ 0.42.0: Screenshot (right-click on an empty place)
    /// <summary>4x: the window is drawn again at four times its size (vector, like a Figma export), not a screen grab enlarged.</summary>
    private const double ShotScale = 4;
    private string? _lastShot;
    private DispatcherTimer? _toastTimer;
    private Point? _shotStart;

    private void OnTakeScreenshot(object sender, RoutedEventArgs e) =>
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => SaveShot(new Rect(0, 0, AppRoot.ActualWidth, AppRoot.ActualHeight)));

    private void OnSelectScreenshot(object sender, RoutedEventArgs e)
    {
        _shotStart = null;
        ShotFrame.Visibility = Visibility.Collapsed;
        SetShade(null);
        ShotVeil.Visibility = Visibility.Visible;
        ShotHint.Visibility = Visibility.Visible;
        ShotVeil.Dispatcher.BeginInvoke(() =>
        {
            Canvas.SetLeft(ShotHint, Math.Max(0, (ShotVeil.ActualWidth - ShotHint.ActualWidth) / 2));
            ShotVeil.Focusable = true;
            ShotVeil.Focus();
            Keyboard.Focus(ShotVeil);
        }, DispatcherPriority.Loaded);
        PreviewKeyDown += OnShotKey;
    }

    private void OnShotKey(object sender, KeyEventArgs e)
    {
        if (e.Key != Key.Escape) return;
        e.Handled = true;
        EndSelect();
    }

    private void EndSelect()
    {
        PreviewKeyDown -= OnShotKey;
        if (ShotVeil.IsMouseCaptured) ShotVeil.ReleaseMouseCapture();
        ShotVeil.Visibility = Visibility.Collapsed;
        _shotStart = null;
    }

    /// <summary>The veil over everything but <paramref name="hole"/> (the area being selected stays clear).</summary>
    private void SetShade(Rect? hole)
    {
        // 0.43.0: the window's size (the veil is not laid out yet when it opens: it must cover everything at once)
        var all = new RectangleGeometry(new Rect(0, 0, Math.Max(1, AppRoot.ActualWidth), Math.Max(1, AppRoot.ActualHeight)));
        if (hole is not { } h || h.Width < 1 || h.Height < 1) { ShotShade.Data = all; return; }
        ShotShade.Data = new GeometryGroup { FillRule = FillRule.EvenOdd, Children = { all, new RectangleGeometry(h) } };
    }

    private Rect SelRect(Point a, Point b)
    {
        var r = new Rect(a, b);
        r.Intersect(new Rect(0, 0, AppRoot.ActualWidth, AppRoot.ActualHeight));
        return r;
    }

    private void OnVeilDown(object sender, MouseButtonEventArgs e)
    {
        _shotStart = e.GetPosition(ShotVeil);
        ShotHint.Visibility = Visibility.Collapsed;
        ShotVeil.CaptureMouse();
        e.Handled = true;
    }

    private void OnVeilMove(object sender, MouseEventArgs e)
    {
        if (_shotStart is not { } a || e.LeftButton != MouseButtonState.Pressed) return;
        var r = SelRect(a, e.GetPosition(ShotVeil));
        if (r.IsEmpty) return;
        SetShade(r);
        Canvas.SetLeft(ShotFrame, r.X);
        Canvas.SetTop(ShotFrame, r.Y);
        ShotFrame.Width = r.Width;
        ShotFrame.Height = r.Height;
        ShotFrame.Visibility = Visibility.Visible;
    }

    private void OnVeilUp(object sender, MouseButtonEventArgs e)
    {
        if (_shotStart is not { } a) return;
        var r = SelRect(a, e.GetPosition(ShotVeil));
        EndSelect();
        if (r.IsEmpty || r.Width < 4 || r.Height < 4) return;
        if (MessageBox.Show(this, Loc.T("Shot.Confirm"), Loc.T("Shot.Menu"), MessageBoxButton.YesNo, MessageBoxImage.Question) != MessageBoxResult.Yes) return;
        Dispatcher.BeginInvoke(DispatcherPriority.ApplicationIdle, () => SaveShot(r));
    }

    /// <summary>The area of the window drawn at 4x (3x / 2x if the picture would be too big), saved as PNG on the Desktop.</summary>
    private void SaveShot(Rect area)
    {
        try
        {
            AppRoot.UpdateLayout();
            BitmapSource? bmp = null;
            foreach (var scale in new[] { ShotScale, 3, 2, 1 })
            {
                try { bmp = Render(area, scale); break; }
                catch (Exception ex) when (ex is OutOfMemoryException or ArgumentException or System.Runtime.InteropServices.COMException) { bmp = null; }
            }
            if (bmp == null) return;
            var desktop = Environment.GetFolderPath(Environment.SpecialFolder.DesktopDirectory);
            var path = System.IO.Path.Combine(desktop, $"DEEPMATH Screenshot {DateTime.Now:yyyy-MM-dd HH-mm-ss}.png");
            var enc = new PngBitmapEncoder();
            enc.Frames.Add(BitmapFrame.Create(bmp));
            using (var fs = System.IO.File.Create(path)) enc.Save(fs);
            _lastShot = path;
            ShowToast(Loc.F("Shot.Saved", System.IO.Path.GetFileName(path)));
        }
        catch (Exception ex) { ShowToast(ex.Message); }
    }

    private BitmapSource Render(Rect area, double scale)
    {
        int w = (int)Math.Ceiling(area.Width * scale), h = (int)Math.Ceiling(area.Height * scale);
        var dv = new DrawingVisual();
        RenderOptions.SetBitmapScalingMode(dv, BitmapScalingMode.HighQuality);
        using (var ctx = dv.RenderOpen())
        {
            var size = new Rect(0, 0, area.Width, area.Height);
            ctx.DrawRectangle(Background ?? Brushes.White, null, size);    // the window's own background behind transparent parts
            ctx.DrawRectangle(new VisualBrush(AppRoot)
            {
                Viewbox = area, ViewboxUnits = BrushMappingMode.Absolute, Stretch = Stretch.Fill,
                AlignmentX = AlignmentX.Left, AlignmentY = AlignmentY.Top,
            }, null, size);
        }
        var rtb = new RenderTargetBitmap(w, h, 96 * scale, 96 * scale, PixelFormats.Pbgra32);
        rtb.Render(dv);
        rtb.Freeze();
        return rtb;
    }

    private void ShowToast(string text)
    {
        ShotToastText.Text = text;
        ShotToast.Visibility = Visibility.Visible;
        _toastTimer?.Stop();
        _toastTimer = new DispatcherTimer { Interval = TimeSpan.FromSeconds(5) };
        _toastTimer.Tick += (_, _) => { _toastTimer?.Stop(); ShotToast.Visibility = Visibility.Collapsed; };
        _toastTimer.Start();
    }

    private void OnOpenScreenshot(object sender, RoutedEventArgs e)
    {
        ShotToast.Visibility = Visibility.Collapsed;
        if (_lastShot != null && System.IO.File.Exists(_lastShot)) Shell.Open(_lastShot);
    }
}
