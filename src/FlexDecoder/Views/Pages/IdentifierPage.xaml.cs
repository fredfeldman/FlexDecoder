using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class IdentifierPage : Page
{
    public IdentifierPage(IdentifierViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
