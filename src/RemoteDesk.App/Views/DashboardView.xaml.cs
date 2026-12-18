using System.ComponentModel;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Input;
using RemoteDesk.App.ViewModels;

namespace RemoteDesk.App.Views;

public partial class DashboardView : UserControl
{
    private DashboardViewModel? _boundVm;

    public DashboardView()
    {
        InitializeComponent();
        DataContextChanged += OnDataContextChanged;
        Unloaded += (_, _) => DetachViewModel();
    }

    private void OnDataContextChanged(object sender, DependencyPropertyChangedEventArgs e)
    {
        DetachViewModel();

        if (e.NewValue is DashboardViewModel vm)
        {
            _boundVm = vm;
            _boundVm.PropertyChanged += OnViewModelPropertyChanged;
        }
    }

    private void DetachViewModel()
    {
        if (_boundVm is not null)
        {
            _boundVm.PropertyChanged -= OnViewModelPropertyChanged;
            _boundVm = null;
        }
    }

    private void OnViewModelPropertyChanged(object? sender, PropertyChangedEventArgs e)
    {
        if (e.PropertyName == nameof(DashboardViewModel.AccessPasswordInput)
            && _boundVm is not null
            && string.IsNullOrEmpty(_boundVm.AccessPasswordInput)
            && QuickConnectPasswordBox.Password.Length > 0)
        {
            QuickConnectPasswordBox.Clear();
        }
    }

    private void QuickConnectPasswordBox_PasswordChanged(object sender, RoutedEventArgs e)
    {
        if (DataContext is DashboardViewModel vm && sender is PasswordBox box)
        {
            vm.AccessPasswordInput = box.Password;
        }
    }

    private void QuickConnectPasswordBox_KeyDown(object sender, KeyEventArgs e)
    {
        if (e.Key == Key.Return && DataContext is DashboardViewModel vm && vm.ConnectToTargetCommand.CanExecute(null))
        {
            vm.ConnectToTargetCommand.Execute(null);
            e.Handled = true;
        }
    }
}
