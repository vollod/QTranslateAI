using System.Windows;
using System.Windows.Controls;

namespace QTranslateAI.Views;

public partial class OcrView : System.Windows.Controls.UserControl
{
    private bool _isStacked;

    public OcrView()
    {
        InitializeComponent();
    }

    private void OnOcrSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (!e.WidthChanged || OcrImageCard is null || OcrResultsGrid is null)
        {
            return;
        }

        var stack = e.NewSize.Width < 680;
        if (stack == _isStacked)
        {
            return;
        }

        _isStacked = stack;
        if (stack)
        {
            OcrLeftCol.Width = new GridLength(1, GridUnitType.Star);
            OcrGapCol.Width = new GridLength(0);
            OcrRightCol.Width = new GridLength(0);

            OcrTopRow.Height = new GridLength(0.75, GridUnitType.Star);
            OcrGapRow.Height = new GridLength(10);
            OcrBottomRow.Height = new GridLength(1.25, GridUnitType.Star);

            Grid.SetColumn(OcrImageCard, 0);
            Grid.SetRow(OcrImageCard, 0);
            Grid.SetColumn(OcrResultsGrid, 0);
            Grid.SetRow(OcrResultsGrid, 2);
        }
        else
        {
            OcrLeftCol.Width = new GridLength(1, GridUnitType.Star);
            OcrGapCol.Width = new GridLength(12);
            OcrRightCol.Width = new GridLength(1.2, GridUnitType.Star);

            OcrTopRow.Height = new GridLength(1, GridUnitType.Star);
            OcrGapRow.Height = new GridLength(0);
            OcrBottomRow.Height = new GridLength(0);

            Grid.SetColumn(OcrImageCard, 0);
            Grid.SetRow(OcrImageCard, 0);
            Grid.SetColumn(OcrResultsGrid, 2);
            Grid.SetRow(OcrResultsGrid, 0);
        }
    }
}