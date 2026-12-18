using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class GroundStationsPage : Page
{
    public GroundStationsPage(GroundStationsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
