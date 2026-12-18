using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class AlePage : Page
{
    public AlePage(AleViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
