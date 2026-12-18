using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class WefaxPage : Page
{
    public WefaxPage(WefaxViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
