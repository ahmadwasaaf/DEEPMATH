using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;
using System.Windows.Media;
using BatchStudio.Core.Analysis;

namespace BatchStudio.App.Services;

/// <summary>
/// 0.38.0: a TextBlock showing text in pieces, the marked ones (new / changed data) green and bold:
/// &lt;TextBlock svc:InlineSegments.Source="{Binding Marks}" /&gt;.
/// </summary>
public static class InlineSegments
{
    public static readonly DependencyProperty SourceProperty = DependencyProperty.RegisterAttached(
        "Source", typeof(IEnumerable<TextSegment>), typeof(InlineSegments), new PropertyMetadata(null, OnSourceChanged));

    public static IEnumerable<TextSegment>? GetSource(DependencyObject d) => (IEnumerable<TextSegment>?)d.GetValue(SourceProperty);
    public static void SetSource(DependencyObject d, IEnumerable<TextSegment>? value) => d.SetValue(SourceProperty, value);

    private static void OnSourceChanged(DependencyObject d, DependencyPropertyChangedEventArgs e)
    {
        if (d is not TextBlock tb) return;
        tb.Inlines.Clear();
        if (e.NewValue is not IEnumerable<TextSegment> segs) return;
        var green = Application.Current?.TryFindResource("GoodBrush") as Brush ?? Brushes.ForestGreen;
        foreach (var s in segs)
        {
            var parts = s.Text.Split('\n');
            for (int i = 0; i < parts.Length; i++)
            {
                if (i > 0) tb.Inlines.Add(new LineBreak());
                if (parts[i].Length == 0) continue;
                var run = new Run(parts[i]);
                if (s.Marked) { run.Foreground = green; run.FontWeight = FontWeights.Bold; }
                tb.Inlines.Add(run);
            }
        }
    }
}
