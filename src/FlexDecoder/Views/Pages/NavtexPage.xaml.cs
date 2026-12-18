using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class NavtexPage : Page
{
    public NavtexPage(NavtexViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
