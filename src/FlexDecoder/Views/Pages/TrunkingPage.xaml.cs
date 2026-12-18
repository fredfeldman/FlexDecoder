using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class TrunkingPage : Page
{
    public TrunkingPage(TrunkingViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
