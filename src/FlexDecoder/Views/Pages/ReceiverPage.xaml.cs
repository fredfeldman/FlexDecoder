using System.Collections.Specialized;
using System.Windows;
using System.Windows.Controls;
using System.Windows.Threading;
using FlexDecoder.ViewModels;

namespace FlexDecoder.Views.Pages;

public partial class ReceiverPage : Page
{
    public ReceiverPage(ReceiverViewModel viewModel)
    {
        DataContext = viewModel;
        InitializeComponent();

        // The Start buttons sit below the stream list: bring a new stream's card into view, so
        // pressing Start far down the page visibly does something.
        viewModel.Streams.CollectionChanged += OnStreamsChanged;
        Unloaded += (_, _) => viewModel.Streams.CollectionChanged -= OnStreamsChanged;
        Loaded += (_, _) =>
        {
            viewModel.Streams.CollectionChanged -= OnStreamsChanged;
            viewModel.Streams.CollectionChanged += OnStreamsChanged;
        };
    }

    private void OnStreamsChanged(object? sender, NotifyCollectionChangedEventArgs e)
    {
        if (e.Action != NotifyCollectionChangedAction.Add || e.NewItems is not { Count: > 0 } added || !IsLoaded)
        {
            return;
        }

        var item = added[added.Count - 1];
        Dispatcher.BeginInvoke(DispatcherPriority.Loaded, () =>
        {
            if (StreamList.ItemContainerGenerator.ContainerFromItem(item) is FrameworkElement card)
            {
                card.BringIntoView();
            }
        });
    }
}
