using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class AprsPage : Page
{
    public AprsPage(AprsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
