using System.Windows;
using System.Windows.Controls;
using RemoteDesk.App.ViewModels;

namespace RemoteDesk.App.Views;

public partial class SettingsView : UserControl
{
    public SettingsView()
    {
        InitializeComponent();
    }

    private async void SetUnattendedPasswordButton_Click(object sender, RoutedEventArgs e)
    {
        if (DataContext is SettingsViewModel vm)
        {
            await vm.SetUnattendedPasswordAsync(NewPasswordBox.Password, ConfirmPasswordBox.Password);
            NewPasswordBox.Clear();
            ConfirmPasswordBox.Clear();
        }
    }
}
