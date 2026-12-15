using Avalonia.Controls;
using MFAAvalonia.Helper;

namespace MFAAvalonia.Views.UserControls.Settings;

public partial class ExtensionSettingsUserControl : UserControl
{
    public ExtensionSettingsUserControl()
    {
        DataContext = Instances.ExtensionSettingsUserControlModel;
        InitializeComponent();
    }
}
