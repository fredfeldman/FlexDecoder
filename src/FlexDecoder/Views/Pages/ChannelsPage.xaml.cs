using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class ChannelsPage : Page
{
    public ChannelsPage(ChannelsViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
    }
}
