using System.Runtime.InteropServices;
using System.Windows;
using costats.Infrastructure.Windows;

namespace costats.App.Services;

/// <summary>Places the widget in the work-area corner next to the taskbar, wherever the taskbar is docked.</summary>
public sealed class TaskbarPositionService
{
    private enum TaskbarEdge
    {
        Left = 0,
        Top = 1,
        Right = 2,
        Bottom = 3
    }

    public Point GetWidgetPosition(double width, double height, double margin)
    {
        var workArea = SystemParameters.WorkArea;
        var right = workArea.Right - width - margin;
        var bottom = workArea.Bottom - height - margin;

        return GetTaskbarEdge() switch
        {
            TaskbarEdge.Top => new Point(right, workArea.Top + margin),
            TaskbarEdge.Left => new Point(workArea.Left + margin, bottom),
            _ => new Point(right, bottom)
        };
    }

    /// <summary>The edge the taskbar is docked to; bottom when Windows does not say.</summary>
    private static TaskbarEdge GetTaskbarEdge()
    {
        var data = new NativeMethods.AppBarData { CbSize = Marshal.SizeOf<NativeMethods.AppBarData>() };
        return NativeMethods.SHAppBarMessage(NativeMethods.AbmGetTaskbarPos, ref data) == 0
            ? TaskbarEdge.Bottom
            : (TaskbarEdge)data.UEdge;
    }
}
