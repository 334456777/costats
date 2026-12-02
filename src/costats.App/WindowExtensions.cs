using System.Windows;
using System.Windows.Input;

namespace costats.App;

internal static class WindowExtensions
{
    /// <summary>Moves a borderless window with the mouse while the left button that started the drag is down.</summary>
    public static void TryDragMove(this Window window, MouseButtonEventArgs e)
    {
        if (e.ButtonState != MouseButtonState.Pressed)
        {
            return;
        }

        try
        {
            window.DragMove();
        }
        catch (InvalidOperationException)
        {
            // DragMove throws when the button was released before it ran.
        }
    }
}
