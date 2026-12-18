using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class MasterLogPage : Page
{
    public MasterLogPage(MasterLogViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
