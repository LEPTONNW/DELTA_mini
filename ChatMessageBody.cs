using System.Windows;
using System.Windows.Automation;
using System.Windows.Controls;
using System.Windows.Controls.Primitives;
using System.Windows.Media;

namespace DELTA_mini;

public sealed class ChatMessageBody : StackPanel
{
    public static readonly DependencyProperty MessageProperty = DependencyProperty.Register(
        nameof(Message), typeof(ChatMessage), typeof(ChatMessageBody),
        new PropertyMetadata(null, (control, _) => ((ChatMessageBody)control).UpdateBody()));

    public ChatMessage? Message
    {
        get => (ChatMessage?)GetValue(MessageProperty);
        set => SetValue(MessageProperty, value);
    }

    private void UpdateBody()
    {
        Children.Clear();
        if (Message is not { } message)
            return;

        if (!string.IsNullOrWhiteSpace(message.Content))
        {
            TextBoxBase text = ChatDocumentRenderer.Create(message.Content) is { } document
                ? new RichTextBox { Document = document, IsDocumentEnabled = false }
                : new TextBox { Text = message.Content, TextWrapping = TextWrapping.Wrap };
            text.IsReadOnly = true;
            text.IsTabStop = false;
            text.Padding = new Thickness(0);
            text.BorderThickness = new Thickness(0);
            text.Background = Brushes.Transparent;
            text.Foreground = Brushes.WhiteSmoke;
            text.HorizontalScrollBarVisibility = ScrollBarVisibility.Disabled;
            text.VerticalScrollBarVisibility = ScrollBarVisibility.Disabled;
            AutomationProperties.SetName(text, message.Author);
            Children.Add(text);
        }

        foreach (ChatImage attachment in message.Images)
        {
            var image = new Image
            {
                Source = attachment.Preview,
                Stretch = Stretch.Uniform,
                StretchDirection = StretchDirection.DownOnly,
                HorizontalAlignment = HorizontalAlignment.Left,
                MaxHeight = 440,
                Margin = new Thickness(0, Children.Count == 0 ? 0 : 8, 0, 0),
                ToolTip = attachment.Description
            };
            AutomationProperties.SetName(image, attachment.Description);
            Children.Add(image);
        }
    }
}
