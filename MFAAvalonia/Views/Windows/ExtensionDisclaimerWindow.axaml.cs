using Avalonia.Controls;
using Avalonia.Interactivity;
using MFAAvalonia.Helper;
using SukiUI.Controls;
using System.Threading.Tasks;

namespace MFAAvalonia.Views.Windows;

public partial class ExtensionDisclaimerWindow : SukiWindow
{
    public ExtensionDisclaimerWindow()
    {
        InitializeComponent();
    }

    private void Agree_Click(object sender, RoutedEventArgs e) => Close(true);

    private void Decline_Click(object sender, RoutedEventArgs e) => Close(false);

    public static async Task<bool> ShowAsync(Window? owner = null)
    {
        var dialogTask = await DispatcherHelper.RunOnMainThreadAsync(() =>
        {
            var window = new ExtensionDisclaimerWindow();
            return window.ShowDialog<bool>(owner ?? Instances.RootView);
        });
        return await dialogTask;
    }
}
