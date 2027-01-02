using System;
using System.Windows;
using System.Windows.Controls;

namespace Win11DesktopApp.Helpers
{
    /// <summary>
    /// Gives a dialog its usual size, and only as much as there is when the window is smaller.
    /// The dialog itself stays unscaled: its own scrolling parts take the loss.
    /// </summary>
    public sealed class FitBox : Decorator
    {
        public static readonly DependencyProperty UsualWidthProperty = DependencyProperty.Register(
            nameof(UsualWidth), typeof(double), typeof(FitBox),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        public static readonly DependencyProperty UsualHeightProperty = DependencyProperty.Register(
            nameof(UsualHeight), typeof(double), typeof(FitBox),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        /// <summary>Below this width <see cref="IsNarrow"/> is true, so that columns can go under each other.</summary>
        public static readonly DependencyProperty NarrowBelowProperty = DependencyProperty.Register(
            nameof(NarrowBelow), typeof(double), typeof(FitBox),
            new FrameworkPropertyMetadata(0d, FrameworkPropertyMetadataOptions.AffectsMeasure));

        private static readonly DependencyPropertyKey IsNarrowKey = DependencyProperty.RegisterReadOnly(
            nameof(IsNarrow), typeof(bool), typeof(FitBox), new PropertyMetadata(false));

        public static readonly DependencyProperty IsNarrowProperty = IsNarrowKey.DependencyProperty;

        public double UsualWidth { get => (double)GetValue(UsualWidthProperty); set => SetValue(UsualWidthProperty, value); }
        public double UsualHeight { get => (double)GetValue(UsualHeightProperty); set => SetValue(UsualHeightProperty, value); }
        public double NarrowBelow { get => (double)GetValue(NarrowBelowProperty); set => SetValue(NarrowBelowProperty, value); }
        public bool IsNarrow => (bool)GetValue(IsNarrowProperty);

        protected override Size MeasureOverride(Size constraint)
        {
            var size = new Size(Math.Min(UsualWidth, constraint.Width), Math.Min(UsualHeight, constraint.Height));
            SetValue(IsNarrowKey, size.Width < NarrowBelow);
            Child?.Measure(size);
            return size;
        }
    }
}
