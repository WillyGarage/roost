using System.Windows;
using System.Windows.Controls;
using System.Windows.Documents;

using Brush = System.Windows.Media.Brush;

namespace Roost.App;

/// <summary>
/// Renders a TextBlock as alternating plain and emphasised runs, so a search can highlight
/// every part of a title that the query matched rather than one contiguous stretch.
///
/// An attached property rather than a value converter because Inlines is not a dependency
/// property and cannot be bound. The row builds the segments; the view just draws them.
/// </summary>
public static class Highlight
{
    /// <param name="Hit">True when this run matched the query and should stand out.</param>
    public sealed record Segment(string Text, bool Hit);

    public static readonly DependencyProperty SegmentsProperty =
        DependencyProperty.RegisterAttached(
            "Segments",
            typeof(IReadOnlyList<Segment>),
            typeof(Highlight),
            new PropertyMetadata(null, OnChanged));

    /// <summary>Colour for matched runs. Falls back to the TextBlock's own foreground.</summary>
    public static readonly DependencyProperty HitBrushProperty =
        DependencyProperty.RegisterAttached(
            "HitBrush",
            typeof(Brush),
            typeof(Highlight),
            new PropertyMetadata(null, OnChanged));

    public static void SetSegments(DependencyObject target, IReadOnlyList<Segment>? value) =>
        target.SetValue(SegmentsProperty, value);

    public static IReadOnlyList<Segment>? GetSegments(DependencyObject target) =>
        (IReadOnlyList<Segment>?)target.GetValue(SegmentsProperty);

    public static void SetHitBrush(DependencyObject target, Brush? value) =>
        target.SetValue(HitBrushProperty, value);

    public static Brush? GetHitBrush(DependencyObject target) =>
        (Brush?)target.GetValue(HitBrushProperty);

    /// <summary>
    /// Rebuilds from whichever of the two properties is set right now, rather than from the
    /// one that just changed. XAML applies attributes in document order and bindings resolve
    /// later still, so either can arrive first.
    /// </summary>
    private static void OnChanged(DependencyObject target, DependencyPropertyChangedEventArgs e)
    {
        if (target is not TextBlock block)
            return;

        block.Inlines.Clear();

        if (GetSegments(block) is not { } segments)
            return;

        var hit = GetHitBrush(block);

        foreach (var segment in segments)
        {
            var run = new Run(segment.Text);

            if (segment.Hit)
            {
                run.FontWeight = FontWeights.SemiBold;

                if (hit is not null)
                    run.Foreground = hit;
            }

            block.Inlines.Add(run);
        }
    }

    // -----------------------------------------------------------------------
    // building
    // -----------------------------------------------------------------------

    private static readonly IReadOnlyList<Segment> Nothing = [];

    /// <summary>A single unmatched run: text with no search behind it.</summary>
    public static IReadOnlyList<Segment> Plain(string text) =>
        text.Length == 0 ? Nothing : [new Segment(text, false)];

    /// <summary>
    /// Splits <paramref name="text"/> around <paramref name="ranges"/>. Overlapping ranges
    /// are merged, so two query terms that hit the same characters do not produce empty runs
    /// or double-emphasise.
    /// </summary>
    public static IReadOnlyList<Segment> Split(string text, List<(int Start, int End)> ranges)
    {
        if (text.Length == 0)
            return Nothing;

        if (ranges.Count == 0)
            return [new Segment(text, false)];

        ranges.Sort((a, b) => a.Start.CompareTo(b.Start));

        var merged = new List<(int Start, int End)>(ranges.Count);

        foreach (var range in ranges)
        {
            if (merged.Count > 0 && range.Start <= merged[^1].End)
                merged[^1] = (merged[^1].Start, Math.Max(merged[^1].End, range.End));
            else
                merged.Add(range);
        }

        var segments = new List<Segment>(merged.Count * 2 + 1);
        var cursor = 0;

        foreach (var (start, end) in merged)
        {
            if (start > cursor)
                segments.Add(new Segment(text[cursor..start], false));

            segments.Add(new Segment(text[start..end], true));
            cursor = end;
        }

        if (cursor < text.Length)
            segments.Add(new Segment(text[cursor..], false));

        return segments;
    }

    /// <summary>Every occurrence of <paramref name="term"/>, appended to <paramref name="into"/>.</summary>
    public static void Occurrences(List<(int Start, int End)> into, string text, string term)
    {
        if (term.Length == 0)
            return;

        var at = 0;

        while (at <= text.Length - term.Length)
        {
            var found = text.IndexOf(term, at, StringComparison.OrdinalIgnoreCase);

            if (found < 0)
                return;

            into.Add((found, found + term.Length));
            at = found + 1;
        }
    }
}
