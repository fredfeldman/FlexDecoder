using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class SimulatorPage : Page
{
    public SimulatorPage(SimulatorViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
