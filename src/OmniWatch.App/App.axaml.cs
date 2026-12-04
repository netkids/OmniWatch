using Avalonia;
using Avalonia.Controls.ApplicationLifetimes;
using Avalonia.Markup.Xaml;
using OmniWatch.App.ViewModels;
using OmniWatch.App.Views;
using OmniWatch.Core.Models;

namespace OmniWatch.App;

public partial class App : Application
{
    public override void Initialize()
    {
        AvaloniaXamlLoader.Load(this);
    }

    public static void ApplyFontScale(UiFontScale scale)
    {
        if (Current is null) return;

        var (xs, sm, md, lg, sidebarW, slotPad) = scale switch
        {
            UiFontScale.Medium => (12.0, 13.5, 15.0, 18.0, 330.0, new Thickness(9, 5)),
            UiFontScale.Large => (14.0, 16.0, 18.0, 21.0, 372.0, new Thickness(12, 7)),
            _ => (10.0, 11.0, 12.0, 15.0, 292.0, new Thickness(6, 3)) // Small (current baseline)
        };

        Current.Resources["FontSizeXs"] = xs;
        Current.Resources["FontSizeSm"] = sm;
        Current.Resources["FontSizeMd"] = md;
        Current.Resources["FontSizeLg"] = lg;
        Current.Resources["SidebarWidth"] = sidebarW;
        Current.Resources["SlotButtonPadding"] = slotPad;
    }

    public override void OnFrameworkInitializationCompleted()
    {
        if (ApplicationLifetime is IClassicDesktopStyleApplicationLifetime desktop)
        {
            var vm = new MainWindowViewModel();
            var win = new MainWindow { DataContext = vm };
            desktop.MainWindow = win;
            desktop.ShutdownRequested += async (_, _) => await vm.DisposeAsync();
        }

        base.OnFrameworkInitializationCompleted();
    }
}
