using System.Windows;
using AgentWorkspace.Desktop.Controls;
using Xunit;

namespace AgentWorkspace.Desktop.Tests;

public sealed class ResizeBufferedPresenterTests
{
    [DesktopFact]
    public void RapidNativeResizeKeepsTheTextConstraintUntilTheNextLayout()
    {
        var completed = new TaskCompletionSource();
        var thread = new Thread(() =>
        {
            try
            {
                var text = new LayoutProbe();
                var viewport = new ResizeBufferedPresenter { Child = text };
                Layout(1100);
                viewport.IsResizing = true;
                for (int width = 1090; width >= 800; width -= 10) Layout(width);
                Assert.Equal(1, text.Measures);
                Assert.Equal(1100, text.LastWidth);
                viewport.IsResizing = false;
                Layout(800);
                Assert.Equal(2, text.Measures);
                Assert.Equal(800, text.LastWidth);
                Assert.Equal(800, text.RenderSize.Width);
                completed.SetResult();

                void Layout(double width)
                {
                    var size = new Size(width, 500);
                    viewport.Measure(size);
                    viewport.Arrange(new Rect(new Point(), size));
                }
            }
            catch (Exception error) { completed.SetException(error); }
        });
        thread.SetApartmentState(ApartmentState.STA);
        thread.Start();
        completed.Task.WaitAsync(TimeSpan.FromSeconds(10)).GetAwaiter().GetResult();
    }

    private sealed class LayoutProbe : FrameworkElement
    {
        public int Measures { get; private set; }
        public double LastWidth { get; private set; }
        protected override Size MeasureOverride(Size availableSize)
        {
            Measures++;
            LastWidth = availableSize.Width;
            return availableSize;
        }
    }
}
