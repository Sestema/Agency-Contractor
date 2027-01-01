using System;
using System.Collections.Generic;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Data;
using System.Windows.Documents;
using System.Windows.Media;
using System.Windows.Media.Animation;

namespace Win11DesktopApp.Views
{
    /// <summary>A soft colour over a field whose value somebody else has just changed; it fades away by itself.</summary>
    internal sealed class ChangedMark : Adorner
    {
        private static readonly Duration Time = TimeSpan.FromSeconds(5);
        private readonly Brush _brush;

        private ChangedMark(UIElement field, Brush brush) : base(field)
        {
            _brush = brush;
            IsHitTestVisible = false;
        }

        protected override void OnRender(DrawingContext drawing)
        {
            var place = new Rect(AdornedElement.RenderSize);
            place.Inflate(4, 2);
            drawing.DrawRoundedRectangle(_brush, null, place, 5, 5);
        }

        public static void Show(FrameworkElement screen, IReadOnlySet<string> fields)
        {
            if (screen.TryFindResource("AccentBrush") is not Brush brush)
                return;
            foreach (var field in Find(screen, fields))
            {
                if (AdornerLayer.GetAdornerLayer(field) is not { } layer)
                    continue;
                var mark = new ChangedMark(field, brush) { Opacity = 0 };
                layer.Add(mark);
                var fade = new DoubleAnimationUsingKeyFrames { Duration = Time };
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromPercent(0.05)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0.24, KeyTime.FromPercent(0.6)));
                fade.KeyFrames.Add(new LinearDoubleKeyFrame(0, KeyTime.FromPercent(1)));
                fade.Completed += (_, _) => layer.Remove(mark);
                mark.BeginAnimation(OpacityProperty, fade);
            }
        }

        internal static IEnumerable<FrameworkElement> Find(DependencyObject parent, IReadOnlySet<string> fields)
        {
            for (var i = 0; i < VisualTreeHelper.GetChildrenCount(parent); i++)
            {
                var child = VisualTreeHelper.GetChild(parent, i);
                if (child is UIElement { IsVisible: false })
                    continue;
                var text = child switch { TextBox => TextBox.TextProperty, TextBlock => TextBlock.TextProperty, _ => null };
                if (text != null && BindingOperations.GetBinding(child, text) is { } binding && fields.Contains(PathOf(binding.Path?.Path)))
                    yield return (FrameworkElement)child;
                else
                    foreach (var deeper in Find(child, fields))
                        yield return deeper;
            }
        }

        // The few fields that the card shows through a property of its own.
        private static string PathOf(string? path) => path switch
        {
            "BankAccountNumber" or "BankName" or "RodneCislo" => $"Data.{path}",
            "InsuranceCompanyFullDisplay" => "Data.InsuranceCompanyFull",
            "HighestEducationDisplay" => "Data.HighestEducationCode",
            "ProfileNoteDraft" => "Data.ProfileNote",
            _ => path ?? string.Empty
        };
    }
}
