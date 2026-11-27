using System.Windows;
using System.Windows.Input;
using QTranslateAI.ViewModels;
using WpfDataFormats = System.Windows.DataFormats;
using WpfDragDropEffects = System.Windows.DragDropEffects;
using WpfDragEventArgs = System.Windows.DragEventArgs;
using WpfKeyEventArgs = System.Windows.Input.KeyEventArgs;

namespace QTranslateAI.Views;

public partial class ChatView : System.Windows.Controls.UserControl
{
    public ChatView()
    {
        InitializeComponent();
    }

    private void OnPromptPreviewKeyDown(object sender, WpfKeyEventArgs e)
    {
        if (DataContext is not ChatViewModel vm)
        {
            return;
        }

        if (e.Key == Key.V && (Keyboard.Modifiers & ModifierKeys.Control) == ModifierKeys.Control)
        {
            if (vm.TryAttachClipboardImage())
            {
                e.Handled = true;
            }
            return;
        }

        if (e.Key == Key.Enter && (Keyboard.Modifiers & ModifierKeys.Shift) != ModifierKeys.Shift)
        {
            e.Handled = true;
            if (vm.SendMessageCommand.CanExecute(null))
            {
                vm.SendMessageCommand.Execute(null);
            }
        }
    }

    private void OnChatDragOver(object sender, WpfDragEventArgs e)
    {
        if (e.Data.GetDataPresent(WpfDataFormats.FileDrop))
        {
            e.Effects = WpfDragDropEffects.Copy;
        }
        else
        {
            e.Effects = WpfDragDropEffects.None;
        }
        e.Handled = true;
    }

    private void OnMessagePreviewMouseWheel(object sender, MouseWheelEventArgs e)
    {
        if (e.Handled)
        {
            return;
        }

        e.Handled = true;
        var targetOffset = MessagesScroll.VerticalOffset - (e.Delta / 2.5);
        MessagesScroll.ScrollToVerticalOffset(Math.Max(0, Math.Min(MessagesScroll.ScrollableHeight, targetOffset)));
    }

    private async void OnChatDrop(object sender, WpfDragEventArgs e)
    {
        if (DataContext is not ChatViewModel vm)
        {
            return;
        }

        if (e.Data.GetData(WpfDataFormats.FileDrop) is string[] files)
        {
            foreach (var file in files)
            {
                await vm.AttachFileFromPathAsync(file);
            }
        }
    }
}