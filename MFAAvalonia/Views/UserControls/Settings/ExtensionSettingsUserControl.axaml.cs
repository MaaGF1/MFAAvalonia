using Avalonia.Controls;
using Avalonia.Interactivity;
using MFAAvalonia.Helper;
using MFAAvalonia.ViewModels.UsersControls.Settings;

namespace MFAAvalonia.Views.UserControls.Settings;

public partial class ExtensionSettingsUserControl : UserControl
{
    public ExtensionSettingsUserControl()
    {
        DataContext = Instances.ExtensionSettingsUserControlModel;
        InitializeComponent();
    }

    private void ReclaimLuna_Click(object? sender, RoutedEventArgs e)
    {
        var model = DataContext as ExtensionSettingsUserControlModel
                    ?? Instances.ExtensionSettingsUserControlModel;
        model.ReclaimLuna();
    }
}
