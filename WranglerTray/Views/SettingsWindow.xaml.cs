using System.Windows;
using WranglerTray.ViewModels;

namespace WranglerTray.Views;

public partial class SettingsWindow : Window
{
    public SettingsWindow(SettingsViewModel viewModel)
    {
        InitializeComponent();
        DataContext = viewModel;
        Closed += (_, _) => viewModel.Dispose();
    }

    public void ScrollToUpdates() => Dispatcher.BeginInvoke(() => UpdatesSection.BringIntoView());
}
