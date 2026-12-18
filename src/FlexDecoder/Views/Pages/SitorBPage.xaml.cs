using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class SitorBPage : Page
{
    public SitorBPage(SitorBViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
