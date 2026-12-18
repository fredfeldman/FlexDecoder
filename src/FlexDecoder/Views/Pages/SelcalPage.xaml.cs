using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class SelcalPage : Page
{
    public SelcalPage(SelcalViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
