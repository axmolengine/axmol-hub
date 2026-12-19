using System.Runtime.InteropServices;

namespace AxmolHub;

/// <summary>
/// Shared Objective-C runtime P/Invoke bindings and <c>NSString</c> / global-block helpers for macOS services.
/// Single-file specialized <c>objc_msgSend</c> signatures (such as struct-bearing AppKit drawing calls) stay in
/// their owning service file.
/// </summary>
internal static class MacObjcInterop
{
    internal const string LibObjc = "/usr/lib/libobjc.A.dylib";

    [DllImport(LibObjc, EntryPoint = "objc_getClass")]
    internal static extern nint Class(string name);

    [DllImport(LibObjc, EntryPoint = "sel_registerName")]
    internal static extern nint Sel(string name);

    [DllImport(LibObjc, EntryPoint = "objc_allocateClassPair")]
    internal static extern nint AllocateClassPair(nint superclass, string name, nuint extraBytes);

    [DllImport(LibObjc, EntryPoint = "objc_registerClassPair")]
    internal static extern void RegisterClassPair(nint type);

    [DllImport(LibObjc, EntryPoint = "class_addMethod")]
    internal static extern byte AddMethod(nint type, nint selector, nint implementation, byte[] types);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern nint Send(nint receiver, nint selector);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoid(nint receiver, nint selector);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern byte SendByte(nint receiver, nint selector);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern int SendInt(nint receiver, nint selector);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern nint Send(nint receiver, nint selector, nint argument);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoid(nint receiver, nint selector, nint argument);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern byte SendByte(nint receiver, nint selector, nint argument);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern nint Send(nint receiver, nint selector, byte argument);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoid(nint receiver, nint selector, byte argument);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoid(nint receiver, nint selector, double argument);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern nint SendUtf8(nint receiver, nint selector,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string value);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern nint Send(nint receiver, nint selector, nint first, nint second);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoid(nint receiver, nint selector, nint first, nint second);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern nint Send(nint receiver, nint selector, nint first, nint second, nint third);

    [DllImport(LibObjc, EntryPoint = "objc_msgSend")]
    internal static extern void SendVoid(nint receiver, nint selector, nint first, nint second, nint third);

    internal static string? ReadNSStringOrNull(nint value)
        => value != 0 && Send(value, Sel("UTF8String")) is not 0 and var utf8
            ? Marshal.PtrToStringUTF8(utf8)
            : null;

    internal static string ReadNSString(nint value) => ReadNSStringOrNull(value) ?? "";

    /// <summary>Creates an autoreleased <c>NSString</c> via <c>stringWithUTF8String:</c>.</summary>
    internal static nint AutoreleasedNSString(string value)
        => SendUtf8(Class("NSString"), Sel("stringWithUTF8String:"), value);

    /// <summary>Resolves <c>_NSConcreteGlobalBlock</c> from <c>libSystem.B.dylib</c>, or returns 0 when unavailable.</summary>
    internal static nint ResolveGlobalBlockIsa()
    {
        if (!OperatingSystem.IsMacOS()) return 0;
        try
        {
            var lib = NativeLibrary.Load("/usr/lib/libSystem.B.dylib");
            return NativeLibrary.TryGetExport(lib, "_NSConcreteGlobalBlock", out var isa) ? isa : 0;
        }
        catch (Exception)
        {
            return 0;
        }
    }

    /// <summary>Owns an <c>NSString</c> rather than leaning on an autorelease pool that a .NET thread may
    /// never drain: <c>alloc/initWithUTF8String:</c> gives +1 and disposing releases it.</summary>
    internal sealed class OwnedNSString : IDisposable
    {
        internal nint Value { get; private set; }

        internal OwnedNSString(string value)
        {
            var allocated = Send(Class("NSString"), Sel("alloc"));
            if (allocated == 0) return;
            Value = SendUtf8(allocated, Sel("initWithUTF8String:"), value);
        }

        public void Dispose()
        {
            if (Value == 0) return;
            SendVoid(Value, Sel("release"));
            Value = 0;
        }
    }
}
