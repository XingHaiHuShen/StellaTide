using System.Runtime.InteropServices;
using static StellaTide.Mac.Infrastructure.AppKit.ObjC;

namespace StellaTide.Mac.Infrastructure.AppKit;

// Cocoa keeps function pointers for the lifetime of a class. A selector may
// still be called after its original registration stack frame is gone.
internal static class NativeClass
{
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void ActionMethod(nint self, nint command, nint sender);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate byte ReopenMethod(nint self, nint command, nint application, byte visible);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate nuint TerminateMethod(nint self, nint command, nint application);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void DrawMethod(nint self, nint command, Rect dirty);
    [UnmanagedFunctionPointer(CallingConvention.Cdecl)]
    internal delegate void Observer(nint self, nint command, nint key, nint source, nint changes, nint context);

    private static readonly List<Delegate> Methods = [];

    internal static nint Create(string name, string parent, Action<nint> register)
    {
        var cls = AllocateClass(Class(parent), name, 0);
        if (cls == 0) throw new InvalidOperationException("Failed to allocate an AppKit class.");
        register(cls);
        RegisterClass(cls);
        return cls;
    }

    internal static void Bind<T>(nint cls, string name, T method, string encoding) where T : Delegate
    {
        Methods.Add(method);
        if (AddMethod(cls, Sel(name), Marshal.GetFunctionPointerForDelegate(method), encoding) == 0)
        {
            throw new InvalidOperationException("Failed to register an AppKit callback.");
        }
    }
}
