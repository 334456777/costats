namespace costats.Application.Shell;

/// <summary>Window material behind a borderless window.</summary>
public enum BackdropKind
{
    /// <summary>Mica, for long-lived windows such as Settings.</summary>
    Mica,

    /// <summary>Acrylic, for transient flyouts such as the tray widget.</summary>
    Acrylic
}

public interface IGlassBackdropService
{
    /// <summary>True on Windows 11 22H2 and later, where DWM draws Mica and Acrylic.</summary>
    bool IsSupported { get; }

    /// <summary>Applies rounded corners, the backdrop material and its light or dark tint.</summary>
    void ApplyBackdrop(IntPtr hwnd, BackdropKind kind, bool dark);
}
