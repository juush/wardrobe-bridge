using System.Reflection;
using System.Runtime.InteropServices;

namespace WardrobeBridge.Security;

/// <summary>
/// The one and only P/Invoke surface for libmpv, deliberately INTERNAL to this file so no
/// draw-thread code can reach a blocking mpv call: the player types (<c>MpvPlayback</c>,
/// <c>MpvRenderer</c>, <c>MpvSupervisor</c>) are the only callers and they run mpv commands on
/// their own worker threads. Structural stall prevention: a synchronous <c>mpv_*</c> call waits
/// on mpv's core, and the core can stall, so the game thread must never make one.
///
/// The library is loaded ONLY from the plugin's verified mediadeps path
/// (<c>pluginConfigs/WardrobeBridge/mediadeps/mpv/libmpv-2.dll</c>) through a
/// <see cref="NativeLibrary.SetDllImportResolver"/> — the AetherPhone MediaDependencies.NativeLoader
/// pattern. A host without the pinned, trust-checked DLL gets a <see cref="DllNotFoundException"/>
/// on the first call, which the supervisor turns into the "video unavailable" state (audio of
/// record keeps playing).
/// </summary>
internal static class MpvNative
{
    /// <summary>The P/Invoke library name (all EntryPoints below bind to it).</summary>
    private const string Library = MpvCore.Library;

    private static string? s_resolvedPath;
    private static bool s_resolverRegistered;
    private static readonly object s_gate = new();

    /// <summary>The verified libmpv path the resolver loads from (set once by
    /// <see cref="Register"/>; null until the supervisor has located the installed component via
    /// <see cref="MediaSetupRules"/> / <see cref="MediaComponentPlan"/>).</summary>
    public static string? ResolvedPath => Volatile.Read(ref s_resolvedPath);

    /// <summary>Register the DllImport resolver for libmpv-2 and remember the verified path.
    /// Called once by <see cref="MpvSupervisor"/> before the first player start. Idempotent; a
    /// second call re-points the path (a reinstall during a session).</summary>
    public static void Register(string verifiedLibraryPath)
    {
        lock (s_gate)
        {
            Volatile.Write(ref s_resolvedPath, verifiedLibraryPath);
            if (s_resolverRegistered) return;
            s_resolverRegistered = true;
            NativeLibrary.SetDllImportResolver(typeof(MpvNative).Assembly, Resolve);
        }
    }

    /// <summary>True when the verified library path is set and the file exists on disk.</summary>
    public static bool LibraryPresent
    {
        get
        {
            var path = Volatile.Read(ref s_resolvedPath);
            if (string.IsNullOrEmpty(path)) return false;
            try { return File.Exists(path); } catch { return false; }
        }
    }

    private static IntPtr Resolve(string name, Assembly assembly, DllImportSearchPath? searchPath)
    {
        if (!name.Equals(Library, StringComparison.Ordinal)) return IntPtr.Zero;
        var location = Volatile.Read(ref s_resolvedPath);
        if (string.IsNullOrEmpty(location))
            throw new DllNotFoundException("The verified libmpv is not installed (no mediadeps path).");
        if (NativeLibrary.TryLoad(location, out var handle)) return handle;
        throw new DllNotFoundException($"Could not load the verified libmpv from {location}.");
    }

    // ---- the ~18 entry points (C API, cdecl, UTF-8 strings) --------------------------------

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr mpv_create();

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_initialize(IntPtr ctx);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_set_option_string(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string data);

    [DllImport(Library, EntryPoint = "mpv_command", CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_command(IntPtr ctx, IntPtr[] args);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_command_async(IntPtr ctx, ulong replyUserdata, IntPtr[] args);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_get_property_async(IntPtr ctx, ulong replyUserdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_observe_property(IntPtr ctx, ulong replyUserdata,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string name, int format);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_request_log_messages(IntPtr ctx,
        [MarshalAs(UnmanagedType.LPUTF8Str)] string minimumLevel);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr mpv_wait_event(IntPtr ctx, double timeout);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_abort_async_command(IntPtr ctx, ulong replyUserdata);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern IntPtr mpv_error_string(int error);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_free(IntPtr data);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_free_node_contents(ref MpvNode node);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_terminate_destroy(IntPtr ctx);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_render_context_create(ref IntPtr result, IntPtr ctx, IntPtr parameters);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern ulong mpv_render_context_update(IntPtr ctx);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern int mpv_render_context_render(IntPtr ctx, IntPtr parameters);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_render_context_set_update_callback(IntPtr ctx, MpvRenderUpdateFn callback,
        IntPtr callbackContext);

    [DllImport(Library, CallingConvention = CallingConvention.Cdecl)]
    internal static extern void mpv_render_context_free(IntPtr ctx);

    /// <summary>The render update callback signature (mpv_render_update_fn).</summary>
    internal delegate void MpvRenderUpdateFn(IntPtr callbackContext);

    /// <summary>mpv_node: a 16-byte union + format (matches client.h: u union at 0, format at 8).</summary>
    [StructLayout(LayoutKind.Explicit, Size = 16)]
    internal struct MpvNode
    {
        [FieldOffset(0)] public long Integer;
        [FieldOffset(0)] public IntPtr List;
        [FieldOffset(8)] public int Format;
    }

    /// <summary>mpv_node_list: count, values pointer, keys pointer.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvNodeList
    {
        public int Count;
        public IntPtr Values;
        public IntPtr Keys;
    }

    /// <summary>mpv_render_param: type + data pointer (8 bytes + IntPtr).</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvRenderParam
    {
        public int Type;
        public IntPtr Data;
    }

    /// <summary>mpv_event: event_id (4), error (4), reply_userdata (8), data (pointer). Matches
    /// client.h's mpv_event layout; the event-specific payloads are read with offsets.</summary>
    [StructLayout(LayoutKind.Sequential)]
    internal struct MpvEvent
    {
        public int EventId;
        public int Error;
        public ulong ReplyUserData;
        public IntPtr Data;
    }

    // ---- helpers (free the UTF-8 argv blocks) ----------------------------------------------

    /// <summary>Build a NULL-terminated UTF-8 argv array from managed strings. Callers must free
    /// every block with <see cref="FreeArgv"/>. A null entry becomes a NULL pointer (mpv's
    /// argv sentinel).</summary>
    internal static IntPtr[] AllocArgv(IReadOnlyList<string?> args)
    {
        var pointers = new IntPtr[args.Count];
        for (var i = 0; i < args.Count; i++)
        {
            if (args[i] is { } value) pointers[i] = Marshal.StringToCoTaskMemUTF8(value);
        }
        return pointers;
    }

    internal static void FreeArgv(IntPtr[] pointers)
    {
        for (var i = 0; i < pointers.Length; i++)
        {
            if (pointers[i] != IntPtr.Zero) Marshal.FreeCoTaskMem(pointers[i]);
        }
    }

    /// <summary>The managed text for an mpv error code (mpv_error_string).</summary>
    internal static string ErrorText(int error)
    {
        try
        {
            var pointer = mpv_error_string(error);
            return pointer == IntPtr.Zero
                ? error.ToString(System.Globalization.CultureInfo.InvariantCulture)
                : Marshal.PtrToStringUTF8(pointer) ?? error.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
        catch
        {
            return error.ToString(System.Globalization.CultureInfo.InvariantCulture);
        }
    }
}
