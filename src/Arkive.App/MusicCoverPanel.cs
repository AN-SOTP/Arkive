using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace Arkive.App;

// Fixed-height tiles allow direct jumps to a playing song. Only realise the visible
// rows and one row either side, including while a new search replaces the items.
public sealed class MusicCoverPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty TileWidthProperty = DependencyProperty.Register(nameof(TileWidth), typeof(double),
        typeof(MusicCoverPanel), new FrameworkPropertyMetadata(156d, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public double TileWidth { get => (double)GetValue(TileWidthProperty); set => SetValue(TileWidthProperty, value); }
    public bool ScaleHeight { get; set; }
    public double ColumnGap { get; set; }
    private double TileHeight => ScaleHeight ? Math.Round(189 + (TileWidth - 182) * .68) : 191;
    private int _columns = 1;
    private int _first;
    private double _offset;

    protected override Size MeasureOverride(Size available)
    {
        var items = ItemsControl.GetItemsOwner(this);
        int count = items.Items.Count;
        ViewportWidth = double.IsFinite(available.Width) ? available.Width : TileWidth;
        _columns = Math.Max(1, (int)(ViewportWidth / TileWidth));
        ExtentHeight = Math.Ceiling((double)count / _columns) * TileHeight;
        ViewportHeight = double.IsFinite(available.Height) ? available.Height : ExtentHeight;
        _offset = Math.Clamp(_offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        ScrollOwner?.InvalidateScrollInfo();

        int start = Math.Max(0, (int)(_offset / TileHeight) - 1) * _columns;
        int end = Math.Min(count, ((int)Math.Ceiling((_offset + ViewportHeight) / TileHeight) + 1) * _columns);
        var children = InternalChildren;
        var generator = ItemContainerGenerator;
        for (int i = children.Count - 1; i >= 0; i--)
        {
            var position = new GeneratorPosition(i, 0);
            int index = generator.IndexFromGeneratorPosition(position);
            if (index >= start && index < end) continue;
            generator.Remove(position, 1);
            RemoveInternalChildRange(i, 1);
        }
        _first = start;
        if (end > start)
        {
            using var generation = generator.StartAt(generator.GeneratorPositionFromIndex(start), GeneratorDirection.Forward, true);
            for (int i = start; i < end; i++)
            {
                var child = (UIElement)generator.GenerateNext(out bool created);
                if (created)
                {
                    InsertInternalChild(i - start, child);
                    generator.PrepareItemContainer(child);
                }
                child.Measure(new Size(Math.Max(0, (ViewportWidth + ColumnGap) / _columns - ColumnGap), TileHeight));
            }
        }
        return new Size(ViewportWidth, ViewportHeight);
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        double pitch = (finalSize.Width + ColumnGap) / _columns;
        for (int i = 0; i < InternalChildren.Count; i++)
        {
            int index = _first + i;
            InternalChildren[i].Arrange(new Rect(index % _columns * pitch, index / _columns * TileHeight - _offset,
                Math.Max(0, pitch - ColumnGap), TileHeight));
        }
        return finalSize;
    }

    protected override void BringIndexIntoView(int index)
    {
        double top = index / _columns * TileHeight;
        if (top < _offset) SetVerticalOffset(top);
        else if (top + TileHeight > _offset + ViewportHeight)
            SetVerticalOffset(top + TileHeight - ViewportHeight);
    }

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        if (visual == this || !IsAncestorOf(visual)) return Rect.Empty;
        var bounds = visual.TransformToAncestor(this).TransformBounds(rectangle);
        double before = _offset;
        if (bounds.Top < 0) SetVerticalOffset(before + bounds.Top);
        else if (bounds.Bottom > ViewportHeight) SetVerticalOffset(before + bounds.Bottom - ViewportHeight);
        bounds.Offset(0, before - _offset);
        return bounds;
    }

    public void SetVerticalOffset(double offset)
    {
        offset = Math.Clamp(offset, 0, Math.Max(0, ExtentHeight - ViewportHeight));
        if (offset == _offset) return;
        _offset = offset;
        InvalidateMeasure();
        ScrollOwner?.InvalidateScrollInfo();
    }

    public double ExtentWidth => ViewportWidth;
    public double ExtentHeight { get; private set; }
    public double ViewportWidth { get; private set; }
    public double ViewportHeight { get; private set; }
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; }
    public ScrollViewer? ScrollOwner { get; set; }
    public void LineUp() => SetVerticalOffset(_offset - TileHeight);
    public void LineDown() => SetVerticalOffset(_offset + TileHeight);
    public void MouseWheelUp() => LineUp();
    public void MouseWheelDown() => LineDown();
    public void PageUp() => SetVerticalOffset(_offset - ViewportHeight);
    public void PageDown() => SetVerticalOffset(_offset + ViewportHeight);
    public void SetHorizontalOffset(double offset) { }
    public void LineLeft() { }
    public void LineRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void PageLeft() { }
    public void PageRight() { }
}
