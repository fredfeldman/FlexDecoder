using System.Windows.Controls;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class MessagesPage : Page
{
    private bool _loadedOnce;

    public MessagesPage(MessagesViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();
        viewModel.RowAdded += (_, row) =>
        {
            if (viewModel.AutoScroll && IsLoaded)
            {
                Grid.ScrollIntoView(row);
            }
        };
        Loaded += async (_, _) =>
        {
            if (!_loadedOnce)
            {
                _loadedOnce = true;
                await viewModel.ReloadAsync();
            }
        };
    }
}
