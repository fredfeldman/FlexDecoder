using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class DscPage : Page
{
    public DscPage(DscViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
