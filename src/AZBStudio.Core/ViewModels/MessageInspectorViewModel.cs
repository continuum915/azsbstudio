using CommunityToolkit.Mvvm.ComponentModel;
using CommunityToolkit.Mvvm.Input;

namespace AZBStudio.Core.ViewModels;

/// <summary>One message's details beside a list: MassTransit fields, properties and body. Shared by Capture and Live.</summary>
public sealed partial class MessageInspectorViewModel(Action<MessageRowViewModel>? editAndSend = null) : ObservableObject
{
    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(HasMessage), nameof(Body), nameof(BodyTitle), nameof(Properties), nameof(MassTransit), nameof(IsMassTransit))]
    [NotifyCanExecuteChangedFor(nameof(EditAndSendCommand))]
    public partial MessageRowViewModel? Message { get; set; }

    public bool HasMessage => Message is not null;

    [ObservableProperty]
    [NotifyPropertyChangedFor(nameof(Body), nameof(BodyTitle), nameof(EnvelopeToggleText))]
    public partial bool ShowEnvelope { get; set; }

    public string EnvelopeToggleText => ShowEnvelope ? "Show message only" : "Show envelope";

    [RelayCommand]
    private void ToggleEnvelope() => ShowEnvelope = !ShowEnvelope;

    public bool IsMassTransit => Message?.IsMassTransit == true;

    public string BodyTitle => IsMassTransit && !ShowEnvelope ? "Message" : "Body";

    public string Body => Message switch
    {
        null => string.Empty,
        { Envelope: { } envelope } when !ShowEnvelope => envelope.Payload,
        var row => MessagesViewModel.PrettyBody(row.Message.Body),
    };

    public IReadOnlyList<PropertyRow> Properties => Message is { } row ? MessagesViewModel.Describe(row.Message) : [];

    public IReadOnlyList<PropertyRow> MassTransit =>
        Message is { Envelope: { } envelope } row ? MessagesViewModel.DescribeMassTransit(envelope, row.Message) : [];

    private bool CanEditAndSend() => editAndSend is not null && Message is not null;

    /// <summary>Opens "Routing &amp; send" with this message loaded.</summary>
    [RelayCommand(CanExecute = nameof(CanEditAndSend))]
    private void EditAndSend()
    {
        if (Message is { } row)
        {
            editAndSend?.Invoke(row);
        }
    }
}
