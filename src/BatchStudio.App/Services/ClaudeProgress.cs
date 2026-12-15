using System.Windows.Threading;
using BatchStudio.Core.Entities;
using CommunityToolkit.Mvvm.ComponentModel;

namespace BatchStudio.App.Services;

/// <summary>
/// 0.56.0 (N19): an ESTIMATED percentage while Claude works. Claude gives no progress of its own, so the bar moves by the
/// average time of the past reviews (kept apart for a plain review and one with online research), waits at 95% until
/// Claude ends, then shows 100%.
/// </summary>
public sealed partial class ClaudeProgress : ObservableObject
{
    public static AppSettings? Settings { get; set; }
    public static Action? Save { get; set; }

    [ObservableProperty] private double _percent;
    [ObservableProperty] private string _text = "";

    private DispatcherTimer? _timer;
    private DateTime _start;
    private bool _research;

    private double Average => Math.Clamp(_research ? Settings?.ClaudeAvgResearchSeconds ?? 50 : Settings?.ClaudeAvgReviewSeconds ?? 12, 3, 600);

    public void Start(bool research)
    {
        _research = research;
        _start = DateTime.UtcNow;
        Percent = 0;
        Text = "0%";
        _timer?.Stop();
        _timer = new DispatcherTimer(DispatcherPriority.Background) { Interval = TimeSpan.FromMilliseconds(250) };
        _timer.Tick += (_, _) => Step();
        _timer.Start();
    }

    private void Step()
    {
        var t = (DateTime.UtcNow - _start).TotalSeconds;
        var avg = Average;
        // up to 90% by the usual time, then slowly towards 95% - never 100% before Claude has ended
        var p = t < avg ? 90 * t / avg : 90 + 5 * (1 - Math.Exp(-(t - avg) / avg));
        Percent = Math.Min(95, p);
        Text = $"{(int)Percent}%";
    }

    public void End(bool ok)
    {
        _timer?.Stop();
        _timer = null;
        var t = (DateTime.UtcNow - _start).TotalSeconds;
        Percent = 100;
        Text = "100%";
        if (!ok || Settings == null || t < 1) return;
        // the next estimate: the usual time, moved toward this one
        if (_research) Settings.ClaudeAvgResearchSeconds = Math.Round(Settings.ClaudeAvgResearchSeconds * 0.7 + t * 0.3, 1);
        else Settings.ClaudeAvgReviewSeconds = Math.Round(Settings.ClaudeAvgReviewSeconds * 0.7 + t * 0.3, 1);
        try { Save?.Invoke(); } catch { }
    }

    public void Stop()
    {
        _timer?.Stop();
        _timer = null;
    }
}
