using System;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;

namespace Win11DesktopApp.Views
{
    public partial class AddCompanyView : UserControl
    {
        public AddCompanyView()
        {
            InitializeComponent();
        }

        private void Thumb_DragDelta(object sender, DragDeltaEventArgs e)
        {
            double newWidth = SizeBox.ActualWidth + e.HorizontalChange;
            double newHeight = SizeBox.ActualHeight + e.VerticalChange;

            if (newWidth >= 500 && newWidth <= 1200)
                SizeBox.UsualWidth = newWidth;

            if (newHeight >= 400 && newHeight <= 900)
                SizeBox.UsualHeight = newHeight;
        }
    }
}
