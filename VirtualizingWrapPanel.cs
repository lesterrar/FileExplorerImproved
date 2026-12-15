using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace FileExpImproved;

/// A wrap panel that only creates the rows on screen. WPF's WrapPanel creates every item,
/// so a folder with thousands of files in icon view scrolls slowly. Items must all be the same size.
internal sealed class VirtualizingWrapPanel : VirtualizingPanel, IScrollInfo
{
    public static readonly DependencyProperty ItemWidthProperty = DependencyProperty.Register(
        nameof(ItemWidth), typeof(double), typeof(VirtualizingWrapPanel), new FrameworkPropertyMetadata(130.0, FrameworkPropertyMetadataOptions.AffectsMeasure));
    public static readonly DependencyProperty ItemHeightProperty = DependencyProperty.Register(
        nameof(ItemHeight), typeof(double), typeof(VirtualizingWrapPanel), new FrameworkPropertyMetadata(130.0, FrameworkPropertyMetadataOptions.AffectsMeasure));

    public double ItemWidth { get => (double)GetValue(ItemWidthProperty); set => SetValue(ItemWidthProperty, value); }
    public double ItemHeight { get => (double)GetValue(ItemHeightProperty); set => SetValue(ItemHeightProperty, value); }

    double _offset;          // vertical scroll offset, in pixels
    int _columns = 1;
    Size _extent = new(0, 0);
    Size _viewport = new(0, 0);

    // The list this panel belongs to, which owns the item containers.
    ItemsControl Owner => ItemsControl.GetItemsOwner(this);

    public ScrollViewer ScrollOwner { get; set; }
    public bool CanHorizontallyScroll { get; set; }
    public bool CanVerticallyScroll { get; set; } = true;
    public double ExtentWidth => _extent.Width;
    public double ExtentHeight => _extent.Height;
    public double ViewportWidth => _viewport.Width;
    public double ViewportHeight => _viewport.Height;
    public double HorizontalOffset => 0;
    public double VerticalOffset => _offset;

    protected override Size MeasureOverride(Size availableSize)
    {
        var owner = ItemsControl.GetItemsOwner(this);
        int count = owner?.Items.Count ?? 0;
        _columns = Math.Max(1, (int)Math.Floor(availableSize.Width / ItemWidth));
        int rows = (count + _columns - 1) / _columns;
        _extent = new Size(_columns * ItemWidth, rows * ItemHeight);
        _viewport = availableSize;
        ClampOffset(_offset); // keep the scroll position; clamping to 0 here sent every scroll back to the top
        ScrollOwner?.InvalidateScrollInfo();

        var gen = ItemContainerGenerator;
        int firstRow = (int)(_offset / ItemHeight);
        int lastRow = (int)((_offset + availableSize.Height) / ItemHeight);
        int first = firstRow * _columns;
        int last = Math.Min(count - 1, (lastRow + 1) * _columns - 1);

        // Drop the containers that scrolled out of view, then create the ones that came into view.
        for (int i = InternalChildren.Count - 1; i >= 0; i--)
        {
            int index = Owner.ItemContainerGenerator.IndexFromContainer(InternalChildren[i]);
            if (index < first || index > last)
            {
                gen.Remove(new GeneratorPosition(i, 0), 1);
                RemoveInternalChildRange(i, 1);
            }
        }

        // Until the list hands this panel its item generator (the list is still being set up), there is nothing to create.
        if (gen == null) return availableSize;
        if (last >= first)
        {
            var start = gen.GeneratorPositionFromIndex(first);
            int childIndex = start.Offset == 0 ? start.Index : start.Index + 1;
            using (gen.StartAt(start, GeneratorDirection.Forward, true))
            {
                for (int i = first; i <= last; i++, childIndex++)
                {
                    var child = gen.GenerateNext(out bool isNew) as UIElement;
                    if (child == null) continue;
                    if (isNew)
                    {
                        if (childIndex >= InternalChildren.Count) AddInternalChild(child);
                        else InsertInternalChild(childIndex, child);
                        gen.PrepareItemContainer(child);
                    }
                    child.Measure(new Size(ItemWidth, ItemHeight));
                }
            }
        }
        return availableSize;
    }

    protected override Size ArrangeOverride(Size finalSize)
    {
        var gen = ItemContainerGenerator;
        foreach (UIElement child in InternalChildren)
        {
            int index = Owner.ItemContainerGenerator.IndexFromContainer(child);
            if (index < 0) continue;
            double x = (index % _columns) * ItemWidth;
            double y = (index / _columns) * ItemHeight - _offset;
            child.Arrange(new Rect(x, y, ItemWidth, ItemHeight));
        }
        return finalSize;
    }

    void ClampOffset(double value) =>
        _offset = Math.Max(0, Math.Min(value, Math.Max(0, _extent.Height - _viewport.Height)));

    void Scroll(double value)
    {
        double old = _offset;
        ClampOffset(value);
        if (Math.Abs(old - _offset) > 0.5)
        {
            InvalidateMeasure();
            ScrollOwner?.InvalidateScrollInfo();
        }
    }

    public void LineUp() => Scroll(_offset - ItemHeight);
    public void LineDown() => Scroll(_offset + ItemHeight);
    public void PageUp() => Scroll(_offset - _viewport.Height);
    public void PageDown() => Scroll(_offset + _viewport.Height);
    public void MouseWheelUp() => Scroll(_offset - 3 * ItemHeight);
    public void MouseWheelDown() => Scroll(_offset + 3 * ItemHeight);
    public void LineLeft() { }
    public void LineRight() { }
    public void PageLeft() { }
    public void PageRight() { }
    public void MouseWheelLeft() { }
    public void MouseWheelRight() { }
    public void SetHorizontalOffset(double offset) { }
    public void SetVerticalOffset(double offset) => Scroll(offset);

    public Rect MakeVisible(Visual visual, Rect rectangle)
    {
        int index = visual is DependencyObject dob ? Owner.ItemContainerGenerator.IndexFromContainer(dob) : -1;
        if (index >= 0)
        {
            double top = (index / _columns) * ItemHeight;
            if (top < _offset) Scroll(top);
            else if (top + ItemHeight > _offset + _viewport.Height) Scroll(top + ItemHeight - _viewport.Height);
        }
        return rectangle;
    }
}
