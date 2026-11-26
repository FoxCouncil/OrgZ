// Copyright (c) 2026 FoxCouncil (https://github.com/FoxCouncil/OrgZ)

#if WINDOWS

using System.Runtime.CompilerServices;
using System.Runtime.InteropServices;

namespace OrgZ.Tests;

/// <summary>
/// The media keys on Windows. Windows reports a key press by calling a COM object that OrgZ
/// builds by hand (a function table in native memory). These tests are Windows's side of
/// that call: they call the object through its function table, with an event-arguments
/// object built the same way, and read what reaches OrgZ.
///
/// Not tested here: the system media overlay itself. A test that registered with it would
/// put a made-up track on this computer's real overlay and take the media keys away from
/// whatever is playing, for as long as the test runs.
/// </summary>
public sealed unsafe class SmtcServiceTests : IDisposable
{
    private const int S_OK = 0;
    private const int E_NOINTERFACE = unchecked((int)0x80004002);
    private const int E_NOTIMPL = unchecked((int)0x80004001);
    private const int E_FAIL = unchecked((int)0x80004005);

    private static readonly Guid IID_IUnknown = new("00000000-0000-0000-C000-000000000046");
    private static readonly Guid IID_IAgileObject = new("94EA2B94-E9CC-49E0-C0FF-EE64CA8F5B90");
    private static readonly Guid IID_TypedEventHandler = new("0557E996-7B23-5BAE-AA81-EA0D671143A4");
    private static readonly Guid IID_ButtonPressedEventArgs = typeof(ISmtcButtonPressedEventArgs).GUID;

    private readonly List<IntPtr> _native = [];

    public void Dispose()
    {
        ButtonPressedHandlerFactory.Destroy();
        foreach (var block in _native)
        {
            NativeMemory.Free((void*)block);
        }
    }

    // ── The handler, called the way Windows calls it ──────────

    private static int QueryInterface(IntPtr handler, Guid iid, out IntPtr result)
    {
        IntPtr found;
        var hr = ((delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)(*(IntPtr**)handler)[0])(handler, &iid, &found);
        result = found;
        return hr;
    }

    private static uint AddRef(IntPtr handler) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)handler)[1])(handler);

    private static uint Release(IntPtr handler) => ((delegate* unmanaged[Stdcall]<IntPtr, uint>)(*(IntPtr**)handler)[2])(handler);

    private static int Invoke(IntPtr handler, IntPtr args) => ((delegate* unmanaged[Stdcall]<IntPtr, IntPtr, IntPtr, int>)(*(IntPtr**)handler)[3])(handler, IntPtr.Zero, args);

    // ── The event arguments Windows passes: [function table][reference count][button] ──

    private static IntPtr _argsTable;

    private IntPtr ButtonPress(int button)
    {
        if (_argsTable == IntPtr.Zero)
        {
            var table = (IntPtr*)NativeMemory.AllocZeroed((nuint)(7 * IntPtr.Size));
            table[0] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, Guid*, IntPtr*, int>)&ArgsQueryInterface;
            table[1] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&ArgsAddRef;
            table[2] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, uint>)&ArgsRelease;
            table[3] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&ArgsNotImplemented;
            table[4] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&ArgsNotImplemented;
            table[5] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int>)&ArgsNotImplemented;
            table[6] = (IntPtr)(delegate* unmanaged[Stdcall]<IntPtr, int*, int>)&ArgsGetButton;
            _argsTable = (IntPtr)table;   // lives for the test run; every arguments object points at it
        }

        var args = (IntPtr)NativeMemory.AllocZeroed((nuint)(IntPtr.Size + (2 * sizeof(int))));
        *(IntPtr*)args = _argsTable;
        *(int*)(args + IntPtr.Size) = 1;                       // Windows's own reference
        *(int*)(args + IntPtr.Size + sizeof(int)) = button;
        _native.Add(args);
        return args;
    }

    private static int ReferencesTo(IntPtr args) => *(int*)(args + IntPtr.Size);

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ArgsQueryInterface(IntPtr self, Guid* iid, IntPtr* result)
    {
        if (*iid == IID_IUnknown || *iid == IID_ButtonPressedEventArgs)
        {
            *result = self;
            Interlocked.Increment(ref *(int*)(self + IntPtr.Size));
            return S_OK;
        }

        *result = IntPtr.Zero;
        return E_NOINTERFACE;
    }

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ArgsAddRef(IntPtr self) => (uint)Interlocked.Increment(ref *(int*)(self + IntPtr.Size));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static uint ArgsRelease(IntPtr self) => (uint)Interlocked.Decrement(ref *(int*)(self + IntPtr.Size));

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ArgsNotImplemented(IntPtr self) => E_NOTIMPL;

    [UnmanagedCallersOnly(CallConvs = [typeof(CallConvStdcall)])]
    private static int ArgsGetButton(IntPtr self, int* value)
    {
        *value = *(int*)(self + IntPtr.Size + sizeof(int));
        return S_OK;
    }

    // ── Tests ─────────────────────────────────────────────────

    [Theory]
    [InlineData(0, SmtcButton.Play)]
    [InlineData(1, SmtcButton.Pause)]
    [InlineData(2, SmtcButton.Stop)]
    [InlineData(6, SmtcButton.Next)]
    [InlineData(7, SmtcButton.Previous)]
    internal void A_key_press_that_Windows_reports_reaches_OrgZ_as_that_key(int reported, SmtcButton expected)
    {
        var pressed = new List<SmtcButton>();
        var handler = ButtonPressedHandlerFactory.Create(pressed.Add);
        var args = ButtonPress(reported);

        var result = Invoke(handler, args);

        Assert.Equal(S_OK, result);
        Assert.Equal([expected], pressed);

        // OrgZ took a reference to Windows's arguments object to read it, and gave it back.
        Assert.Equal(1, ReferencesTo(args));
    }

    [Fact]
    public void A_report_with_no_arguments_calls_nothing()
    {
        var calls = 0;
        var handler = ButtonPressedHandlerFactory.Create(_ => calls++);

        Assert.Equal(S_OK, Invoke(handler, IntPtr.Zero));
        Assert.Equal(0, calls);
    }

    [Fact]
    public void A_failure_inside_OrgZ_is_reported_to_Windows_as_a_failure_and_goes_no_further()
    {
        var handler = ButtonPressedHandlerFactory.Create(_ => throw new InvalidOperationException("the player was closed"));
        var args = ButtonPress(0);

        // An exception that left this call would end the process: Windows calls it from native code.
        Assert.Equal(E_FAIL, Invoke(handler, args));
        Assert.Equal(1, ReferencesTo(args));
    }

    [Fact]
    public void The_handler_is_each_of_the_three_things_Windows_asks_it_to_be_and_nothing_else()
    {
        var handler = ButtonPressedHandlerFactory.Create(_ => { });

        foreach (var iid in new[] { IID_IUnknown, IID_IAgileObject, IID_TypedEventHandler })
        {
            Assert.Equal(S_OK, QueryInterface(handler, iid, out var same));
            Assert.Equal(handler, same);
            Assert.Equal(1u, Release(handler));   // the question took a reference; this gives it back, and OrgZ's own is left
        }

        Assert.Equal(E_NOINTERFACE, QueryInterface(handler, IID_ButtonPressedEventArgs, out var none));
        Assert.Equal(IntPtr.Zero, none);
        Assert.Equal(2u, AddRef(handler));        // the refused question took no reference
        Assert.Equal(1u, Release(handler));
    }

    [Fact]
    public void A_handler_that_Windows_still_holds_lives_until_Windows_lets_go()
    {
        var calls = 0;
        var handler = ButtonPressedHandlerFactory.Create(_ => calls++);
        Assert.Equal(2u, AddRef(handler));        // Windows registers the handler and keeps a reference

        ButtonPressedHandlerFactory.Destroy();    // OrgZ closes its media-keys service

        // Windows can still call the handler it holds. Nothing is run, and nothing is read from freed memory.
        Assert.Equal(S_OK, Invoke(handler, ButtonPress(0)));
        Assert.Equal(0, calls);

        Assert.Equal(0u, Release(handler));       // the last reference: the handler frees itself here
    }

    [Fact]
    public void A_second_handler_replaces_the_first_and_takes_the_presses()
    {
        var first = new List<SmtcButton>();
        var second = new List<SmtcButton>();
        ButtonPressedHandlerFactory.Create(first.Add);
        var handler = ButtonPressedHandlerFactory.Create(second.Add);

        Invoke(handler, ButtonPress(6));

        Assert.Empty(first);
        Assert.Equal([SmtcButton.Next], second);
    }

    // ── What a key asks the player to do ──────────────────────

    [Theory]
    [InlineData(SmtcButton.Play, "play or pause")]
    [InlineData(SmtcButton.Pause, "play or pause")]
    [InlineData(SmtcButton.Next, "next")]
    [InlineData(SmtcButton.Previous, "previous")]
    [InlineData(SmtcButton.Stop, "")]
    [InlineData(SmtcButton.FastForward, "")]
    [InlineData(SmtcButton.Rewind, "")]
    [InlineData(SmtcButton.Record, "")]
    [InlineData(SmtcButton.ChannelUp, "")]
    internal void A_media_key_asks_the_player_for_one_thing_or_for_nothing(SmtcButton key, string expected)
    {
        using var service = new SmtcService();
        var asked = new List<string>();
        service.PlayPauseRequested += () => asked.Add("play or pause");
        service.NextRequested += () => asked.Add("next");
        service.PreviousRequested += () => asked.Add("previous");

        service.OnButtonPressed(key);

        Assert.Equal(expected.Length == 0 ? [] : [expected], asked);
    }

    [Fact]
    public void A_service_that_was_never_started_takes_every_update_and_closes()
    {
        var service = new SmtcService();

        service.SetPlaybackStatus(MediaPlaybackStatus.Playing);
        service.SetNavigationEnabled(prev: true, next: true);
        service.UpdateMetadata("Downhill", "Night Drive", "Akina Pass", artBytes: [1, 2, 3]);
        service.Dispose();
        service.Dispose();

        Assert.Null(service.InitDiagnostics);
    }

    [Fact]
    public void A_start_with_no_window_fails_with_a_reason_and_registers_nothing()
    {
        using var service = new SmtcService();

        var started = service.Initialize(IntPtr.Zero);

        Assert.False(started);
        Assert.StartsWith("SMTC: ", service.InitDiagnostics);
        Assert.DoesNotContain("Initialized OK", service.InitDiagnostics);

        // Still takes updates, as the app sends them whether or not the start worked.
        service.SetPlaybackStatus(MediaPlaybackStatus.Playing);
        service.UpdateMetadata("Downhill", null, null, null);
    }
}

#endif
