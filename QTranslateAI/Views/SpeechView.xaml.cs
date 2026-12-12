using System.Windows;
using System.Windows.Controls;

namespace QTranslateAI.Views;

public partial class SpeechView : System.Windows.Controls.UserControl
{
    private bool _isStacked;

    public SpeechView()
    {
        InitializeComponent();
    }

    private void OnSpeechScrollSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.HeightChanged && SpeechRootGrid is not null)
        {
            SpeechRootGrid.MinHeight = Math.Max(0, SpeechScroll.ViewportHeight - 24);
        }

        if (!e.WidthChanged)
        {
            return;
        }

        if (PipelineStatusGrid is not null)
        {
            PipelineStatusGrid.Columns = e.NewSize.Width < 620 ? 1 : 3;
        }

        if (DirectPipelineStatusGrid is not null)
        {
            DirectPipelineStatusGrid.Columns = e.NewSize.Width < 620 ? 1 : 2;
        }

        if (LeftSettingsPanel is null || RightSettingsPanel is null)
        {
            return;
        }

        var stack = e.NewSize.Width < 700;
        if (stack == _isStacked)
        {
            return;
        }

        _isStacked = stack;
        if (stack)
        {
            SpeechLeftCol.Width = new GridLength(1, GridUnitType.Star);
            SpeechGapCol.Width = new GridLength(0);
            SpeechRightCol.Width = new GridLength(0);

            SpeechTopRow.Height = GridLength.Auto;
            SpeechGapRow.Height = new GridLength(12);
            SpeechBottomRow.Height = GridLength.Auto;

            Grid.SetColumn(LeftSettingsPanel, 0);
            Grid.SetRow(LeftSettingsPanel, 0);
            Grid.SetColumn(RightSettingsPanel, 0);
            Grid.SetRow(RightSettingsPanel, 2);
        }
        else
        {
            SpeechLeftCol.Width = new GridLength(1, GridUnitType.Star);
            SpeechGapCol.Width = new GridLength(18);
            SpeechRightCol.Width = new GridLength(1, GridUnitType.Star);

            SpeechTopRow.Height = GridLength.Auto;
            SpeechGapRow.Height = new GridLength(0);
            SpeechBottomRow.Height = new GridLength(0);

            Grid.SetColumn(LeftSettingsPanel, 0);
            Grid.SetRow(LeftSettingsPanel, 0);
            Grid.SetColumn(RightSettingsPanel, 2);
            Grid.SetRow(RightSettingsPanel, 0);
        }
    }
}