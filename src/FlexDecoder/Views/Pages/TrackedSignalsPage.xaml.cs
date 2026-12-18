using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class TrackedSignalsPage : Page
{
    public TrackedSignalsPage(TrackedSignalsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
