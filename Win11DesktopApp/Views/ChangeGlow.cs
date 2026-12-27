using System;
using System.Windows;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Win11DesktopApp.Views
{
    /// <summary>A soft light over something that another person has just changed. It fades by itself and never takes a click.</summary>
    internal sealed class ChangeGlow : Adorner
    {
        private readonly Brush _brush;
        private readonly double _radius;

        private ChangeGlow(UIElement on, Brush brush, double radius) : base(on)
        {
            _brush = brush;
            _radius = radius;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawing)
            => drawing.DrawRoundedRectangle(_brush, null, new Rect(AdornedElement.RenderSize), _radius, _radius);

        public static void Show(FrameworkElement on, double radius = 0)
        {
            if (AdornerLayer.GetAdornerLayer(on) is not { } layer || on.TryFindResource("AccentBrush") is not Brush brush)
                return;

            var glow = new ChangeGlow(on, brush, radius);
            layer.Add(glow);
            var light = new DoubleAnimationUsingKeyFrames { FillBehavior = FillBehavior.Stop };
            light.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.Zero)));
            light.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(180))));
            light.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(700))));
            light.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromTimeSpan(TimeSpan.FromMilliseconds(1400))));
            light.Completed += (_, _) => layer.Remove(glow);
            glow.Opacity = 0;
            glow.BeginAnimation(OpacityProperty, light);
        }
    }
}
