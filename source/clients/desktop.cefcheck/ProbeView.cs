using Avalonia.Controls;
using Avalonia.Platform;

// Isolated probe-only host for a native child view. The NSView comes from
// Avalonia's own default child (base.CreateNativeControlCore); the handle is
// exposed only while that view is attached and is cleared before destruction.
internal sealed class ProbeView : NativeControlHost
{
    nint handle;

    /// NSView handle while attached; zero otherwise. Never cache it past Detaching.
    public nint AttachedHandle => handle;

    /// Raised before the native view is destroyed. Native users must stop using it.
    public event Action Detaching;

    protected override IPlatformHandle CreateNativeControlCore(IPlatformHandle parent)
    {
        var control = base.CreateNativeControlCore(parent);
        handle = control.HandleDescriptor == "NSView" ? control.Handle : 0;
        if (handle == 0) Console.Error.WriteLine($"Unexpected native child ({control.HandleDescriptor})");
        return control;
    }

    protected override void DestroyNativeControlCore(IPlatformHandle control)
    {
        var wasAttached = handle != 0;
        handle = 0;
        if (wasAttached) Detaching?.Invoke();
        base.DestroyNativeControlCore(control);
    }
}
