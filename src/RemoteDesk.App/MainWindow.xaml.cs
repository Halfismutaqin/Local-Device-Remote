using System.Windows;
using RemoteDesk.App.ViewModels;

namespace RemoteDesk.App;

public partial class MainWindow : Window
{
    public MainWindow(MainViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
    }
}
