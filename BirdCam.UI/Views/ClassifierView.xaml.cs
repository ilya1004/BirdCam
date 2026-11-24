using System.Windows.Controls;

namespace BirdCam.UI.Views;

public partial class ClassifierView : UserControl
{
    public ClassifierView()
    {
        InitializeComponent();
    }

    private void OnLogTextChanged(object sender, TextChangedEventArgs e)
    {
        if (sender is TextBox box)
        {
            box.ScrollToEnd();
        }
    }
}
