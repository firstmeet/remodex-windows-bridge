using Microsoft.UI.Xaml.Controls;
using Microsoft.UI.Xaml.Navigation;
using RemodexWindows.ViewModels;

namespace RemodexWindows.Pages;

public abstract class PageBase : Page
{
    public ShellViewModel? ViewModel { get; private set; }

    protected override void OnNavigatedTo(NavigationEventArgs e)
    {
        base.OnNavigatedTo(e);
        ViewModel = e.Parameter as ShellViewModel;
        DataContext = ViewModel;
    }
}
