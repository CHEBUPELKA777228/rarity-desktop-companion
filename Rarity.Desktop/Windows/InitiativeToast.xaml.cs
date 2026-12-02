using System.Windows;

namespace Rarity.Desktop.Windows;

public partial class InitiativeToast : Window
{
    private readonly Action talk, later, disable;
    public InitiativeToast(string message, Action talk, Action later, Action disable)
    {
        InitializeComponent(); Message.Text = message; this.talk=talk; this.later=later; this.disable=disable;
        var area=SystemParameters.WorkArea; Left=area.Right-Width-18; Top=area.Bottom-Height-18;
    }
    private void Talk(object sender, RoutedEventArgs e) { Close(); talk(); }
    private void Later(object sender, RoutedEventArgs e) { Close(); later(); }
    private void Disable(object sender, RoutedEventArgs e) { Close(); disable(); }
}
