using System.Windows;

namespace QTranslateAI.Views;

public partial class ModelSettingsView : System.Windows.Controls.UserControl
{
    public ModelSettingsView()
    {
        InitializeComponent();
    }

    private void OnModelSettingsSizeChanged(object sender, SizeChangedEventArgs e)
    {
        if (e.WidthChanged && SlidersGrid is not null)
        {
            SlidersGrid.Columns = e.NewSize.Width < 580 ? 1 : 2;
        }
    }
}