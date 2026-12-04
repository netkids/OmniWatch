using System.Collections.ObjectModel;
using CommunityToolkit.Mvvm.ComponentModel;
using OmniWatch.Core.Models;

namespace OmniWatch.App.ViewModels;

public sealed partial class DvrEndpointItemViewModel : ObservableObject
{
    public DvrEndpoint Endpoint { get; }
    public ObservableCollection<DvrChannelItemViewModel> Channels { get; } = [];

    [ObservableProperty] private bool _isExpanded;
    [ObservableProperty] private string _statusDotColor = "#475569";

    public string Title => Endpoint.DisplayLabel;
    public string Subtitle => $"{Endpoint.Host}:{Endpoint.Port} · {(Endpoint.Protocol == DvrProtocolType.ICatchHttp ? "iCatch HTTP" : "RTSP")}";

    public DvrEndpointItemViewModel(DvrEndpoint endpoint)
    {
        Endpoint = endpoint;
        RebuildChannels();
    }

    public void RebuildChannels()
    {
        Channels.Clear();
        var count = Math.Clamp(Endpoint.ChannelCount, 1, 32);
        for (var i = 0; i < count; i++)
        {
            Channels.Add(new DvrChannelItemViewModel(Endpoint, i));
        }
        OnPropertyChanged(nameof(Title));
        OnPropertyChanged(nameof(Subtitle));
    }
}

public sealed class DvrChannelItemViewModel
{
    public DvrEndpoint Endpoint { get; }
    public int ChannelIndex { get; }
    public string Label => $"CH{ChannelIndex + 1:D2}";
    public string FullLabel => $"{Endpoint.DisplayLabel} · CH{ChannelIndex + 1:D2}";

    public DvrChannelItemViewModel(DvrEndpoint endpoint, int channelIndex)
    {
        Endpoint = endpoint;
        ChannelIndex = channelIndex;
    }
}
